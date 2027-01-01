import {
  cancelRestartCountdown,
  getPendingRestart,
  getServerState,
  getSettings,
  getStatus,
  getServerMetrics,
  getBackups,
  getUpdates,
  type BackupsState,
  type ServerMetrics,
  restartServer,
  setWatchdog,
  startRestartCountdown,
  startServer,
  stopServer,
  updateServer,
  type ManagedProcess,
  type PendingRestart,
  type ServerOperation,
  type ServerState,
  type SettingsState,
  type UpdateStatus,
  type WindroseStatus
} from '../api';
import {
  append,
  createExclusiveRunner,
  el,
  emptyState,
  errorState,
  icon,
  readOnlyNotice,
  rebuildKeepingFocus,
  type ViewContext
} from '../dom';
import { captureServerGuard, confirmAction, type ServerGuard } from '../confirmDialog';
import { createSlotList, createUpdateGate, type Slot } from '../patch';
import { formatDateTime } from '../time';
import { clampPercent, createMetricsPanel, formatBytes, type MetricsPanel } from './metricsPanel';
import { createUpdatePanel, type UpdatePanel } from './updatePanel';
import { renderWatchRuler } from './watchRuler';
import { createRefreshNotice, errorMessage, inGameWarningBlocker, operationKindLabel, readApiFailure } from './viewSupport';

const DASHBOARD_REFRESH_MS = 5000;

function valueText(value: unknown, fallback = 'Unknown'): string {
  if (value === null || value === undefined || value === '') {
    return fallback;
  }
  return String(value);
}

type StateTone = 'ok' | 'warn' | 'neutral' | 'danger';

// The state of the game in the words the page leads with.
function gameHeadline(state: ServerState, uptimeSeconds: number | null, timeZoneId: string): { text: string; detail: string; tone: StateTone } {
  const unresponsiveSince = notRespondingSince(state);
  if (unresponsiveSince) {
    return { text: 'Not responding', detail: `since ${formatDateTime(unresponsiveSince, timeZoneId)}`, tone: 'danger' };
  }

  const game = normalizedState(state.game.state);
  if (game === 'running') {
    return { text: 'Running', detail: uptimeSeconds === null ? '' : `for ${formatUptime(uptimeSeconds)}`, tone: 'ok' };
  }

  const text = valueText(state.game.state);
  // Why it failed or could not be read is worth a line; that a stopped game has no process is not.
  const detail = game === 'stopped' ? '' : state.game.detail ?? '';
  return { text, detail, tone: game === 'stopped' ? 'neutral' : game === 'failed' ? 'danger' : 'warn' };
}

// The game process is up but the server has stopped answering for a while (the field is additive and may be missing).
function notRespondingSince(state: ServerState): string | null {
  return normalizedState(state.game.state) === 'running' && state.notRespondingSince ? state.notRespondingSince : null;
}

function formatUptime(seconds: number | null | undefined): string {
  if (seconds === null || seconds === undefined || !Number.isFinite(seconds) || seconds < 0) {
    return 'Unknown';
  }

  const totalMinutes = Math.floor(seconds / 60);
  const days = Math.floor(totalMinutes / 1440);
  const hours = Math.floor((totalMinutes % 1440) / 60);
  const minutes = totalMinutes % 60;
  if (days > 0) {
    return `${days}d ${hours}h`;
  }

  return hours > 0 ? `${hours}h ${minutes}m` : `${minutes}m`;
}

function operationSummary(operation: ServerOperation): string {
  const finished = operation.finishedAt ? `finished ${operation.finishedAt}` : 'in progress';
  return `${operationKindLabel(operation.kind)} / ${valueText(operation.phase)} by ${valueText(operation.actor)} (${finished})`;
}

type ControlState = {
  disabled: boolean;
  reason: string | null;
};

function normalizedState(state: ManagedProcess['state']): string {
  return String(state).toLowerCase();
}

function controlState(allowed: boolean, reason: string, csrfToken: string | null, activeOperation: ServerOperation | null): ControlState {
  if (!csrfToken) {
    return { disabled: true, reason: 'Write access is not available for this browser session.' };
  }

  if (activeOperation) {
    return { disabled: true, reason: 'An operation is already in progress.' };
  }

  return allowed ? { disabled: false, reason: null } : { disabled: true, reason };
}

function setDisabledReason(control: HTMLButtonElement | HTMLInputElement, state: ControlState): void {
  control.disabled = state.disabled;
  if (state.reason) {
    control.title = state.reason;
    // A button is named by its text, so the reason is added to that name. An input is named by its label and keeps it;
    // the reason reaches assistive technology through the title, as its description.
    if (control instanceof HTMLButtonElement) {
      control.setAttribute('aria-label', `${control.textContent || 'Control'}: ${state.reason}`);
    }
  }
}

function button(label: string, state: ControlState, focusKey: string): HTMLButtonElement {
  const control = el('button', { className: 'button', text: label, attrs: { 'data-focus-key': focusKey } });
  control.type = 'button';
  setDisabledReason(control, state);
  return control;
}

function statusBadge(label: string, value: string, tone: 'ok' | 'warn' | 'neutral' = 'neutral'): HTMLElement {
  const badge = el('div', { className: `metric-badge metric-badge--${tone}` });
  append(badge, el('span', { text: label }), el('strong', { text: value }));
  return badge;
}

function panelAction(label: string, focusId: string, context: ViewContext): HTMLButtonElement {
  const control = el('button', {
    className: 'panel-action',
    attrs: { 'aria-label': label, title: label, 'data-focus-key': 'identity-settings' }
  });
  control.type = 'button';
  control.addEventListener('click', () => context.navigate?.('settings', focusId));
  append(control, icon('settings'));
  return control;
}

async function runAction(
  action: () => Promise<string>,
  report: (message: string) => void,
  refresh: () => void,
  failureMessage: (error: unknown) => string = (error) => (error instanceof Error ? error.message : 'Request failed')
): Promise<void> {
  report('Sending request...');
  try {
    report(await action());
    refresh();
  } catch (error) {
    report(failureMessage(error));
  }
}

async function runOperation(
  action: () => Promise<ServerOperation | { enabled: boolean; mode: unknown }>,
  report: (message: string) => void,
  refresh: () => void
): Promise<void> {
  await runAction(async () => {
    const result = await action();
    if ('message' in result) {
      return result.message || operationSummary(result);
    }

    return `Auto Restart ${result.enabled ? 'enabled' : 'disabled'} (${valueText(result.mode)})`;
  }, report, refresh);
}

function isWatchdogSuspended(state: ServerState): boolean {
  return String(state.watchdogMode).toLowerCase() === 'suspended';
}

function watchdogBadge(state: ServerState): HTMLElement {
  if (isWatchdogSuspended(state)) {
    return statusBadge('Auto Restart', 'Suspended', 'warn');
  }

  return statusBadge('Auto Restart', state.watchdogEnabled ? 'Enabled' : 'Off', state.watchdogEnabled ? 'ok' : 'warn');
}

// Null while the count is not known (WindrosePlus has not answered): zero would read as an empty server.
function onlinePlayerCount(status: WindroseStatus | null): number | null {
  return status?.players ? status.players.filter((player) => player.online !== false).length : null;
}

// Interrupting players is the one consequence an admin cannot see on the button, so the confirm names it.
function confirmDisruptive(
  question: string,
  confirmLabel: string,
  status: WindroseStatus | null,
  scope: { owner: HTMLElement; serverGuard: ServerGuard | undefined }
): Promise<boolean> {
  const online = onlinePlayerCount(status);
  const players = online === null
    ? ' Player count unavailable.'
    : online > 0 ? ` ${online} ${online === 1 ? 'player' : 'players'} online.` : '';
  return confirmAction({ message: `${question}${players}`, confirmLabel, destructive: true, ...scope });
}

function backupScheduleText(enabled: boolean, scheduledText: string, backups: BackupsState | null): string {
  if (!enabled) {
    return 'Off';
  }

  if (!backups) {
    return 'Backup state unavailable';
  }

  if (!backups.runnerAvailable) {
    return 'Backup unavailable';
  }

  if (backups.backups.length === 0) {
    return 'No backups found';
  }

  return scheduledText;
}

function backupScheduleTone(enabled: boolean, backups: BackupsState | null): 'ok' | 'warn' {
  return enabled && backups?.runnerAvailable === true && backups.backups.length > 0 ? 'ok' : 'warn';
}

function renderSchedule(settings: SettingsState, backupsState: BackupsState | null): HTMLElement {
  const panel = el('div', { className: 'schedule-panel' });
  const restart = settings.operations.scheduledRestart;
  const backups = settings.backups;
  append(
    panel,
    statusBadge('Restart', restart.enabled ? `${restart.timeOfDay}${restart.updateFirst ? ', updates first' : ''}` : 'Off', restart.enabled ? 'ok' : 'warn'),
    statusBadge(
      'Hourly backup',
      backupScheduleText(backups.hourlyEnabled, `Every hour at :${String(backups.hourlyMinute).padStart(2, '0')}`, backupsState),
      backupScheduleTone(backups.hourlyEnabled, backupsState)
    ),
    statusBadge(
      'Daily backup',
      backupScheduleText(backups.dailyEnabled, backups.dailyTimeOfDay, backupsState),
      backupScheduleTone(backups.dailyEnabled, backupsState)
    )
  );
  return el(
    'section',
    { className: 'watch-schedule', attrs: { 'aria-label': 'Automation schedule' } },
    renderWatchRuler(settings, new Date()),
    panel
  );
}

function inviteBadge(code: string, copy: (code: string) => void): HTMLElement {
  const badge = el('div', { className: 'metric-badge metric-badge--neutral' });
  const value = el('div', { className: 'metric-badge__value' });
  append(value, el('strong', { text: code }));
  if (code !== NO_INVITE) {
    // The handler reads the code from the button, because this badge is patched in place and keeps its first listener.
    const copyButton = el('button', {
      className: 'copy-button',
      attrs: { 'aria-label': 'Copy invite code', title: 'Copy invite code', 'data-copy': code, 'data-focus-key': 'copy-invite' }
    });
    copyButton.type = 'button';
    copyButton.addEventListener('click', () => copy(copyButton.dataset.copy ?? ''));
    append(copyButton, icon('copy'));
    append(value, copyButton);
  }

  append(badge, el('span', { text: 'Invite' }), value);
  return badge;
}

const NO_INVITE = 'No invite';

function renderServerIdentity(
  settings: SettingsState,
  status: WindroseStatus | null,
  state: ServerState,
  uptimeSeconds: number | null,
  context: ViewContext,
  copyInvite: (code: string) => void
): HTMLElement {
  const serverName = valueText(status?.serverName || settings.gameServer.serverName, 'Unnamed server');
  const currentPlayers = onlinePlayerCount(status);
  const maxPlayers = settings.gameServer.maxPlayerCount > 0 ? String(settings.gameServer.maxPlayerCount) : '?';
  const access = settings.gameServer.isPasswordProtected ? 'Protected' : 'Open';
  const invite = valueText(settings.gameServer.inviteCode, NO_INVITE);
  const region = valueText(settings.gameServer.region, 'Any region');
  const panel = el('section', { className: 'identity-panel', attrs: { 'aria-label': 'Server identity' } });
  const headline = gameHeadline(state, uptimeSeconds, settings.backups.timeZoneId || settings.operations.scheduledRestart.timeZoneId);
  // Nobody can be on a stopped server, so its count is not missing. An unknown count is a warning, not an empty server.
  const players = normalizedState(state.game.state) === 'stopped'
    ? statusBadge('Players', `Up to ${maxPlayers}`)
    : statusBadge('Players', `${currentPlayers ?? '?'} of ${maxPlayers}`, currentPlayers === null ? 'warn' : 'ok');
  append(
    panel,
    el(
      'div',
      { className: 'identity-panel__title' },
      el('h1', { text: serverName }),
      panelAction('Edit server identity settings', 'settings-server-identity', context)
    ),
    el(
      'p',
      { className: `game-state game-state--${headline.tone}` },
      el('strong', { text: headline.text }),
      headline.detail ? el('span', { text: headline.detail }) : null
    ),
    el(
      'div',
      { className: 'identity-panel__facts' },
      players,
      statusBadge('Access', access),
      inviteBadge(invite, copyInvite),
      statusBadge('Region', region)
    )
  );
  return panel;
}

const COUNTDOWN_DEFAULT_MINUTES = '5';
const COUNTDOWN_MIN_MINUTES = 1;
const COUNTDOWN_MAX_MINUTES = 60;
const COUNTDOWN_REASON_MAX_LENGTH = 200;
const COUNTDOWN_TICK_MS = 1000;
const COUNTDOWN_ERROR_ID = 'countdown-minutes-error';

type PendingRestartRead = {
  pending: PendingRestart | null;
  // Set when the countdown could not be read, so an unknown state is never shown as "no restart pending".
  error: string | null;
};

type DashboardSnapshot = {
  // The shell's server epoch when this was read.
  epoch: number | undefined;
  state: ServerState;
  settings: SettingsState;
  status: WindroseStatus | null;
  backups: BackupsState | null;
  metrics: ServerMetrics | null;
  restart: PendingRestartRead;
  updates: UpdateStatus | null;
  updatesRead: number;
};

// A control that sends a write. Its own disabled state comes from the server state; the view then locks it on top
// while a request is in flight or the state on screen could not be refreshed.
type CountdownTicker = {
  id: string;
  element: HTMLElement;
  executeAtMs: number;
};

// What the admin has typed or triggered survives here, and what the handlers need from the latest read is reached
// through `latest`: the controls are kept across polls, so a handler must not close over the snapshot it was built from.
type DashboardUi = {
  root: HTMLElement;
  updateBeforeRestart: boolean | null;
  // The checkbox that is on screen; the handlers of other controls read the choice from it.
  updateFirstInput: HTMLInputElement | null;
  countdownMinutes: string;
  countdownReason: string;
  // Why the countdown length was refused, shown next to the field; null while the field is acceptable.
  countdownError: string | null;
  // The last action result stays on screen until a newer action replaces it.
  message: string;
  output: HTMLElement;
  latest: DashboardSnapshot | null;
  // The countdown readout that is on screen; null while no restart is pending.
  ticker: CountdownTicker | null;
  // The disabled state a lockable control has before the view locks it on top; see applyActionLock.
  baseDisabled: WeakMap<HTMLElement, boolean>;
  // Wraps a handler so only one action of the view runs at a time, across rebuilds of its controls.
  guard: (action: () => Promise<void>) => () => void;
  // True while a request is in flight or the last refresh failed.
  isLocked: () => boolean;
};

function registerAction<C extends HTMLButtonElement | HTMLInputElement>(ui: DashboardUi, control: C): C {
  ui.baseDisabled.set(control, control.disabled);
  control.dataset.lockable = 'true';
  return control;
}

function applyActionLock(ui: DashboardUi): void {
  const locked = ui.isLocked();
  for (const control of ui.root.querySelectorAll<HTMLButtonElement | HTMLInputElement>('[data-lockable]')) {
    control.disabled = (ui.baseDisabled.get(control) ?? false) || locked;
  }
}

function updateFirstChosen(ui: DashboardUi): boolean {
  return ui.updateFirstInput ? ui.updateFirstInput.checked : ui.updateBeforeRestart === true;
}

function reportMessage(ui: DashboardUi, message: string): void {
  ui.message = message;
  ui.output.textContent = message;
}

function pluralMinutes(minutes: number): string {
  return `${minutes} ${minutes === 1 ? 'minute' : 'minutes'}`;
}

function twoDigits(value: number): string {
  return String(value).padStart(2, '0');
}

function formatRemaining(milliseconds: number): string {
  const totalSeconds = Math.max(0, Math.ceil(milliseconds / 1000));
  const hours = Math.floor(totalSeconds / 3600);
  const minutes = Math.floor((totalSeconds % 3600) / 60);
  const seconds = totalSeconds % 60;
  return hours > 0 ? `${hours}:${twoDigits(minutes)}:${twoDigits(seconds)}` : `${minutes}:${twoDigits(seconds)}`;
}

function countdownText(remainingMs: number): string {
  return remainingMs <= 0 ? 'Restarting now' : `Restart in ${formatRemaining(remainingMs)}`;
}

function countdownMeta(pending: PendingRestart): string {
  const source = pending.source === 'schedule' ? 'Scheduled' : pending.actor ? `Manual by ${pending.actor}` : 'Manual';
  return [source, pending.updateFirst ? 'Update first' : null, pending.reason]
    .filter((part): part is string => Boolean(part))
    .join(' · ');
}

function readFailureDetail(error: unknown, fallback: string): string {
  const failure = readApiFailure(error);
  return failure?.detail || errorMessage(error, fallback);
}

function renderRestartCountdown(
  read: PendingRestartRead,
  context: ViewContext,
  ui: DashboardUi
): { element: HTMLElement | null; ticker: CountdownTicker | null } {
  if (read.error) {
    return {
      element: el('p', { className: 'state state--readonly', text: `Restart countdown unavailable: ${read.error}`, attrs: { role: 'status' } }),
      ticker: null
    };
  }

  const pending = read.pending;
  if (!pending) {
    return { element: null, ticker: null };
  }

  const refreshView = (): void => context.refresh(ui.root);

  const executeAtMs = Date.parse(pending.executeAt);
  const section = el('section', { className: 'restart-countdown', attrs: { 'aria-label': 'Restart countdown' } });
  const time = el('strong', {
    className: 'restart-countdown__time',
    text: Number.isNaN(executeAtMs) ? 'Restart pending' : countdownText(executeAtMs - Date.now()),
    attrs: { role: 'timer' }
  });
  const cancel = registerAction(ui, button('Cancel restart', context.csrfToken
    ? { disabled: false, reason: null }
    : { disabled: true, reason: 'Write access is not available for this browser session.' }, 'cancel-restart'));
  cancel.addEventListener('click', ui.guard(async () => {
    const csrfToken = context.csrfToken;
    if (!csrfToken) {
      return;
    }

    // The server the admin is looking at when the button is pressed; the request names it.
    const serverId = captureServerGuard(context)?.serverId;
    await runAction(
      async () => {
        const result = await cancelRestartCountdown(csrfToken, serverId);
        return result.cancelled ? 'Restart countdown cancelled.' : 'No restart countdown was pending.';
      },
      (message) => reportMessage(ui, message),
      refreshView,
      (error) => readFailureDetail(error, 'Cancelling the restart failed')
    );
  }));

  append(section, time, el('span', { className: 'restart-countdown__meta', text: countdownMeta(pending) }), cancel);
  if (pending.lastWarningError) {
    append(section, el('p', {
      className: 'restart-countdown__warning',
      text: `Warning failed: ${pending.lastWarningError}`,
      attrs: { role: 'status' }
    }));
  }

  return {
    element: section,
    ticker: Number.isNaN(executeAtMs) ? null : { id: pending.id, element: time, executeAtMs }
  };
}

function lockSignature(label: string, state: ControlState): string {
  return JSON.stringify([label, state.disabled, state.reason]);
}

// The elements the slots are placed in. They live as long as the view.
type DashboardShell = {
  notice: HTMLElement;
  // Start, restart and stop sit beside the server's name; what changes less often sits further down.
  actionBar: HTMLElement;
  controlBar: HTMLElement;
  updates: UpdatePanel;
  metrics: MetricsPanel;
};

type DashboardSlots = {
  page: Slot[];
  actions: Slot[];
  controls: Slot[];
};

// Splits the dashboard into regions, each kept while what it shows is unchanged. Display-only regions are patched in
// place on every read (their numbers move); regions with controls are rebuilt only when their own inputs change, so a
// poll that finds the same state leaves every button, field and checkbox where it is.
function dashboardSlots(snapshot: DashboardSnapshot, ui: DashboardUi, context: ViewContext, shell: DashboardShell): DashboardSlots {
  const { state, settings, status, backups, metrics } = snapshot;
  const refreshView = (): void => context.refresh(ui.root);
  const gameState = normalizedState(state.game.state);
  const canStart = ['stopped', 'failed', 'unknown'].includes(gameState);
  const canStop = ['running', 'starting'].includes(gameState);
  const canRestart = ['running', 'failed'].includes(gameState);
  // The server refuses an update only while the game is running; it does not ask for maintenance mode.
  const canUpdate = ['stopped', 'failed'].includes(gameState);
  const startState = controlState(canStart, 'Game is already running.', context.csrfToken, state.activeOperation);
  const stopState = controlState(canStop, 'Game is not running.', context.csrfToken, state.activeOperation);
  const restartState = controlState(canRestart, 'Game must be running or failed before restart.', context.csrfToken, state.activeOperation);
  // A warned restart that cannot warn anyone is misleading, so the control is off and says why.
  const warningBlocker = inGameWarningBlocker(settings.diagnostics.capabilities);
  const warnState = warningBlocker && !restartState.disabled
    ? { disabled: true, reason: warningBlocker }
    : snapshot.restart.pending && !restartState.disabled
      ? { disabled: true, reason: 'A restart countdown is already pending.' }
      : restartState;
  const updateState = controlState(canUpdate, 'Stop the game before updating.', context.csrfToken, state.activeOperation);
  const watchdogState = controlState(true, '', context.csrfToken, state.activeOperation);
  const suspended = isWatchdogSuspended(state);
  const report = (message: string): void => reportMessage(ui, message);
  const timeZoneId = settings.backups.timeZoneId || settings.operations.scheduledRestart.timeZoneId;
  const copyInvite = (code: string): void => {
    const clipboard = typeof navigator === 'undefined' ? undefined : navigator.clipboard;
    if (!clipboard || typeof clipboard.writeText !== 'function') {
      report('Copying is not available in this browser.');
      return;
    }

    clipboard.writeText(code).then(
      () => report('Invite code copied.'),
      (error: unknown) => report(`Copying the invite code failed: ${errorMessage(error, 'request failed')}`)
    );
  };
  // Read when the button is pressed: the players online now, not the ones online when the button was built.
  const latestStatus = (): WindroseStatus | null => ui.latest?.status ?? null;
  // Taken when the button is pressed: an answer given after the selected server changed is not acted on.
  const confirmScope = (): { owner: HTMLElement; serverGuard: ServerGuard | undefined } => ({
    owner: ui.root,
    serverGuard: captureServerGuard(context)
  });

  const actionButton = (
    key: string,
    label: string,
    buttonState: ControlState,
    onClick: () => Promise<void>,
    look: { icon?: string; className?: string } = {},
    present = true
  ): Slot => ({
    key,
    signature: present ? lockSignature(label, buttonState) : 'absent',
    build: () => {
      if (!present) {
        return null;
      }

      const control = registerAction(ui, button(label, buttonState, key));
      if (look.className) {
        control.classList.add(look.className);
      }
      if (look.icon) {
        control.classList.add('button--icon');
        control.prepend(icon(look.icon));
      }
      control.addEventListener('click', ui.guard(onClick));
      return control;
    }
  });

  const updateFirstLabel = (): HTMLElement => {
    const label = el('label', { className: 'check-control' });
    const updateFirst = el('input');
    updateFirst.type = 'checkbox';
    updateFirst.checked = ui.updateBeforeRestart === true;
    updateFirst.addEventListener('change', () => {
      ui.updateBeforeRestart = updateFirst.checked;
    });
    updateFirst.setAttribute('data-focus-key', 'update-first');
    ui.updateFirstInput = updateFirst;
    setDisabledReason(updateFirst, restartState);
    registerAction(ui, updateFirst);
    append(label, updateFirst, el('span', { text: 'Update before restart' }));
    return label;
  };

  const countdownGroup = (): HTMLElement => {
    const group = el('div', { className: 'countdown-control' });
    const minutesInput = el('input', {
      attrs: { 'aria-label': 'Countdown minutes', 'data-focus-key': 'countdown-minutes' }
    });
    minutesInput.type = 'number';
    minutesInput.min = String(COUNTDOWN_MIN_MINUTES);
    minutesInput.max = String(COUNTDOWN_MAX_MINUTES);
    minutesInput.value = ui.countdownMinutes;
    minutesInput.disabled = warnState.disabled;
    // The refusal sits next to the field and is tied to it, so it is read with the field instead of arriving as a
    // separate status message. It is an alert only at the moment it is raised, so it is not announced again when the
    // group is rebuilt.
    const countdownError = el('p', {
      className: 'settings-error countdown-control__error',
      attrs: { id: COUNTDOWN_ERROR_ID }
    });
    const showCountdownError = (message: string | null, announce = false): void => {
      ui.countdownError = message;
      if (announce) {
        countdownError.setAttribute('role', 'alert');
      } else {
        countdownError.removeAttribute('role');
      }

      countdownError.textContent = message ?? '';
      countdownError.hidden = message === null;

      if (message === null) {
        minutesInput.removeAttribute('aria-invalid');
        minutesInput.removeAttribute('aria-describedby');
      } else {
        minutesInput.setAttribute('aria-invalid', 'true');
        minutesInput.setAttribute('aria-describedby', COUNTDOWN_ERROR_ID);
      }
    };
    showCountdownError(ui.countdownError);
    minutesInput.addEventListener('input', () => {
      ui.countdownMinutes = minutesInput.value;
      showCountdownError(null);
    });
    const reasonInput = el('input', {
      attrs: { 'aria-label': 'Restart reason', 'data-focus-key': 'countdown-reason', placeholder: 'Reason (optional)' }
    });
    reasonInput.type = 'text';
    reasonInput.maxLength = COUNTDOWN_REASON_MAX_LENGTH;
    reasonInput.value = ui.countdownReason;
    reasonInput.disabled = warnState.disabled;
    reasonInput.addEventListener('input', () => {
      ui.countdownReason = reasonInput.value;
    });

    const warnButton = registerAction(ui, button('Warn & restart', warnState, 'warn-restart'));
    warnButton.addEventListener('click', ui.guard(async () => {
      const csrfToken = context.csrfToken;
      if (!csrfToken) {
        return;
      }

      const minutes = Number(minutesInput.value);
      if (minutesInput.value.trim() === '' || !Number.isInteger(minutes) || minutes < COUNTDOWN_MIN_MINUTES || minutes > COUNTDOWN_MAX_MINUTES) {
        showCountdownError(`Countdown must be a whole number of minutes between ${COUNTDOWN_MIN_MINUTES} and ${COUNTDOWN_MAX_MINUTES}.`, true);
        minutesInput.focus();
        return;
      }

      const reason = reasonInput.value.trim();
      const updateFirst = updateFirstChosen(ui);
      const action = updateFirst ? 'update and restart' : 'restart';
      const scope = confirmScope();
      const confirmed = await confirmDisruptive(
        `Warn players, then ${action} the server in ${pluralMinutes(minutes)}?`,
        'Start countdown',
        latestStatus(),
        scope
      );
      if (!confirmed) {
        return;
      }

      await runAction(
        async () => {
          const pending = await startRestartCountdown(
            { minutes, updateFirst, ...(reason ? { reason } : {}) },
            csrfToken,
            scope.serverGuard?.serverId
          );
          const scheduled = `Restart scheduled in ${pluralMinutes(minutes)}.`;
          return pending.lastWarningError ? `${scheduled} First warning failed: ${pending.lastWarningError}` : scheduled;
        },
        report,
        refreshView,
        (error) => readFailureDetail(error, 'Starting the restart countdown failed')
      );
    }));

    append(
      group,
      el('span', { className: 'countdown-control__unit', text: 'Restart in' }),
      minutesInput,
      el('span', { className: 'countdown-control__unit', text: 'min' }),
      reasonInput,
      warnButton,
      countdownError,
      warningBlocker && warnState.reason === warningBlocker
        ? el('p', { className: 'state state--readonly countdown-control__note', text: warningBlocker })
        : null
    );
    return group;
  };

  const actions: Slot[] = [
    actionButton('start', 'Start', startState, async () => {
      const csrfToken = context.csrfToken;
      if (csrfToken) {
        const serverId = captureServerGuard(context)?.serverId;
        await runOperation(() => startServer(csrfToken, serverId), report, refreshView);
      }
    }, { icon: 'play', className: 'button--primary' }),
    actionButton('stop', 'Stop', stopState, async () => {
      const csrfToken = context.csrfToken;
      const scope = confirmScope();
      if (csrfToken && await confirmDisruptive('Stop the server?', 'Stop server', latestStatus(), scope)) {
        await runOperation(() => stopServer(csrfToken, scope.serverGuard?.serverId), report, refreshView);
      }
    }, { icon: 'square' }),
    actionButton('restart', 'Restart', restartState, async () => {
      const csrfToken = context.csrfToken;
      const updateFirst = updateFirstChosen(ui);
      const question = updateFirst ? 'Update and restart the server?' : 'Restart the server?';
      const scope = confirmScope();
      if (csrfToken && await confirmDisruptive(question, updateFirst ? 'Update and restart' : 'Restart server', latestStatus(), scope)) {
        await runOperation(() => restartServer(csrfToken, updateFirst, scope.serverGuard?.serverId), report, refreshView);
      }
    }, { icon: 'rotate-ccw' }),
    { key: 'update-first', signature: lockSignature('update-first', restartState), build: updateFirstLabel }
  ];

  const controls: Slot[] = [
    actionButton('update', 'Update', updateState, async () => {
      const csrfToken = context.csrfToken;
      const scope = confirmScope();
      if (csrfToken && await confirmDisruptive('Update the server?', 'Update server', latestStatus(), scope)) {
        await runOperation(() => updateServer(csrfToken, false, scope.serverGuard?.serverId), report, refreshView);
      }
    }, { icon: 'download' }),
    {
      key: 'countdown-group',
      signature: JSON.stringify([warnState.disabled, warnState.reason, warningBlocker && warnState.reason === warningBlocker]),
      build: countdownGroup
    },
    actionButton(
      'watchdog',
      state.watchdogEnabled ? 'Disable Auto Restart' : 'Enable Auto Restart',
      watchdogState,
      async () => {
        const csrfToken = context.csrfToken;
        if (csrfToken) {
          await runOperation(() => setWatchdog(csrfToken, !state.watchdogEnabled), report, refreshView);
        }
      }
    ),
    actionButton('watchdog-reenable', 'Re-enable auto restart', watchdogState, async () => {
      const csrfToken = context.csrfToken;
      if (csrfToken) {
        await runOperation(() => setWatchdog(csrfToken, true), report, refreshView);
      }
    }, {}, suspended)
  ];

  const pending = snapshot.restart.pending;
  const countdownSignature = JSON.stringify([
    snapshot.restart.error,
    pending && [pending.id, pending.executeAt, pending.source, pending.actor, pending.updateFirst, pending.reason, pending.lastWarningError],
    Boolean(context.csrfToken)
  ]);

  const page: Slot[] = [
    { key: 'refresh-notice', signature: '', build: () => shell.notice },
    { key: 'identity', display: true, build: () => renderServerIdentity(settings, status, state, metrics?.process?.uptimeSeconds ?? null, context, copyInvite) },
    { key: 'actions', signature: '', build: () => shell.actionBar },
    {
      key: 'read-only',
      signature: String(Boolean(context.csrfToken)),
      build: () => readOnlyNotice(context.csrfToken, 'Write access is not available for this browser session.')
    },
    {
      key: 'countdown',
      signature: countdownSignature,
      build: () => {
        const countdown = renderRestartCountdown(snapshot.restart, context, ui);
        ui.ticker = countdown.ticker;
        return countdown.element;
      }
    },
    {
      key: 'suspension',
      display: true,
      build: () => suspended
        ? el('p', { className: 'state state--readonly', text: state.watchdogSuspendedReason || 'Auto restart is suspended.' })
        : null
    },
    { key: 'output', signature: '', build: () => ui.output },
    { key: 'schedule', display: true, build: () => renderSchedule(settings, backups) },
    { key: 'metrics', signature: '', build: () => shell.metrics.element },
    {
      key: 'status',
      display: true,
      build: () => {
        const game = metrics?.process ?? null;
        return el(
          'section',
          { className: 'status-strip', attrs: { 'aria-label': 'Server state' } },
          game ? statusBadge('Game processor', `${clampPercent(game.cpuPercent).toFixed(1)}%`) : null,
          game ? statusBadge('Game memory', formatBytes(game.ramBytes)) : null,
          state.game.processId === null ? null : statusBadge('Process ID', String(state.game.processId)),
          watchdogBadge(state),
          statusBadge('Operation', state.activeOperation ? operationSummary(state.activeOperation) : 'Idle', state.activeOperation ? 'warn' : 'neutral')
        );
      }
    },
    { key: 'updates', signature: '', build: () => shell.updates.element },
    { key: 'controls', signature: '', build: () => shell.controlBar },
    { key: 'log-heading', signature: '', build: () => el('h3', { text: 'Operation log' }) },
    {
      key: 'log',
      display: true,
      build: () => {
        const operationLog = el('div', { className: 'log-list', attrs: { 'aria-label': 'Operation log' } });
        if (state.operationLog.length === 0) {
          append(operationLog, emptyState('No operation log entries.'));
        } else {
          append(operationLog, ...state.operationLog.map((entry) => el('p', { text: entry })));
        }
        return operationLog;
      }
    }
  ];

  return { page, actions, controls };
}

export async function renderDashboardView(context: ViewContext): Promise<HTMLElement> {
  const root = el('section', { className: 'dashboard-view', attrs: { 'aria-label': 'Server overview' } });
  let timer: number | null = null;
  let countdownTimer: number | null = null;
  let refreshedAtZero: string | null = null;
  let refreshToken = 0;
  // True once a snapshot is on screen; a refresh that fails before that has nothing to keep showing.
  let rendered = false;
  // The line that says the snapshot on screen is no longer being refreshed.
  const notice = createRefreshNotice('Server state');
  const gate = createUpdateGate(root);
  const actionBar = el('div', { className: 'server-actions' });
  const controlBar = el('div', { className: 'control-bar' });
  const shell: DashboardShell = { notice: notice.element, actionBar, controlBar, updates: createUpdatePanel(context), metrics: createMetricsPanel() };
  const pageSlots = createSlotList(root);
  const actionSlots = createSlotList(actionBar);
  const controlSlots = createSlotList(controlBar);
  const ui: DashboardUi = {
    root,
    updateBeforeRestart: null,
    updateFirstInput: null,
    countdownMinutes: COUNTDOWN_DEFAULT_MINUTES,
    countdownReason: '',
    countdownError: null,
    message: '',
    output: el('p', { className: 'action-output', attrs: { role: 'status' } }),
    latest: null,
    ticker: null,
    baseDisabled: new WeakMap(),
    // The handlers report their own request failures; anything that still escapes is shown rather than only logged.
    guard: (action) => runner.guard(action, (error) => reportMessage(ui, errorMessage(error, 'Request failed'))),
    isLocked: () => runner.isBusy() || notice.isFailing()
  };
  const runner = createExclusiveRunner(root, () => applyActionLock(ui));

  async function refreshDashboard(): Promise<void> {
    const epoch = context.serverEpoch?.();
    const token = ++refreshToken;
    let statusSettled = false;
    let statusValue: WindroseStatus | null = null;
    const statusPromise = getStatus()
      .then((status) => {
        statusSettled = true;
        statusValue = status;
        return status;
      })
      .catch(() => {
        statusSettled = true;
        statusValue = null;
        return null;
      });
    const updatesRead = shell.updates.beginRead();
    let read: [ServerState, SettingsState, BackupsState | null, ServerMetrics | null, PendingRestartRead, UpdateStatus | null];
    try {
      read = await Promise.all([
        getServerState(),
        getSettings(),
        getBackups().then((backups) => backups).catch(() => null),
        getServerMetrics().then((metrics) => metrics).catch(() => null),
        getPendingRestart()
          .then((pending): PendingRestartRead => ({ pending, error: null }))
          .catch((error: unknown): PendingRestartRead => ({ pending: null, error: errorMessage(error, 'request failed') })),
        getUpdates().catch(() => null)
      ]);
    } catch (error) {
      // A read that was overtaken by a newer one says nothing about the state now.
      if (token !== refreshToken) {
        return;
      }

      throw error;
    }

    if (token !== refreshToken) {
      return;
    }

    const [state, settings, backupsResult, metricsResult, restart, updates] = read;
    shell.metrics.record(metricsResult);
    renderDashboardSnapshot({ epoch, state, settings, status: statusSettled ? statusValue : null, backups: backupsResult, metrics: metricsResult, restart, updates, updatesRead });

    if (!statusSettled) {
      void statusPromise.then((statusResult) => {
        if (statusResult && token === refreshToken && root.isConnected) {
          renderDashboardSnapshot({ epoch, state, settings, status: statusResult, backups: backupsResult, metrics: metricsResult, restart, updates, updatesRead });
        }
      });
    }
  }

  // Reads the state and shows it. A failed read is never swallowed: before the first snapshot it replaces the view, and
  // afterwards it is said above the last snapshot, whose controls are locked until a read succeeds again.
  async function refresh(): Promise<void> {
    try {
      await refreshDashboard();
    } catch (error) {
      if (!rendered) {
        root.replaceChildren(errorState(errorMessage(error, 'Server state unavailable')));
        return;
      }

      notice.fail(error);
      applyActionLock(ui);
    }
  }

  function renderDashboardSnapshot(snapshot: DashboardSnapshot): void {
    // Held back while a press is under way in the view or a confirmation is open, then applied right after.
    gate.run(() => applySnapshot(snapshot));
  }

  function applySnapshot(snapshot: DashboardSnapshot): void {
    ui.latest = snapshot;
    ui.updateBeforeRestart ??= snapshot.settings.operations.scheduledRestart.updateFirst;
    rendered = true;
    context.reportServerState?.(snapshot.state, snapshot.epoch);
    notice.clear();
    shell.updates.show(snapshot.updates, snapshot.updatesRead, snapshot.settings.operations.scheduledRestart.effectiveTimeZoneId);
    shell.metrics.show(snapshot.metrics);
    const slots = dashboardSlots(snapshot, ui, context, shell);
    // A region that is rebuilt would drop keyboard focus (and the caret) with its old element; the key hands it back.
    rebuildKeepingFocus(root, () => {
      pageSlots.sync(slots.page);
      actionSlots.sync(slots.actions);
      controlSlots.sync(slots.controls);
      applyActionLock(ui);
    });
    syncCountdownTimer();
    if (root.querySelector('i[data-lucide]')) {
      root.dispatchEvent(new CustomEvent('wrsm:icons-needed', { bubbles: true }));
    }
  }

  function tickCountdown(): void {
    if (!root.isConnected) {
      stopTimer();
      return;
    }

    const ticker = ui.ticker;
    if (!ticker) {
      return;
    }

    const remaining = ticker.executeAtMs - Date.now();
    const text = countdownText(remaining);
    if (ticker.element.textContent !== text) {
      ticker.element.textContent = text;
    }
    // At zero the server starts the restart; read the new state once instead of waiting out the poll.
    if (remaining <= 0 && refreshedAtZero !== ticker.id) {
      refreshedAtZero = ticker.id;
      void refresh();
    }
  }

  function syncCountdownTimer(): void {
    const shouldRun = timer !== null && ui.ticker !== null;
    if (shouldRun && countdownTimer === null) {
      countdownTimer = window.setInterval(tickCountdown, COUNTDOWN_TICK_MS);
    } else if (!shouldRun && countdownTimer !== null) {
      globalThis.clearInterval(countdownTimer);
      countdownTimer = null;
    }
  }

  function stopTimer(): void {
    if (timer !== null) {
      globalThis.clearInterval(timer);
      timer = null;
    }
    syncCountdownTimer();
  }

  function startTimer(): void {
    if (timer !== null) {
      return;
    }

    if (!root.isConnected) {
      return;
    }

    timer = window.setInterval(() => {
      if (!root.isConnected) {
        stopTimer();
        return;
      }

      void refresh();
    }, DASHBOARD_REFRESH_MS);
    syncCountdownTimer();
  }

  root.addEventListener('wrsm:view-pause', stopTimer);
  root.addEventListener('wrsm:view-activate', startTimer);
  root.addEventListener('wrsm:view-resume', () => {
    startTimer();
    // The countdown kept running on the server while this view was away; show where it stands right now.
    if (ui.ticker) {
      tickCountdown();
    }
    void refresh();
  });
  root.addEventListener('wrsm:view-refresh', () => {
    void refresh();
  });

  await refresh();
  startTimer();

  return root;
}

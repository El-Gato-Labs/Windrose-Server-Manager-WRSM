import {
  getDiagnosticsBundle,
  getSettings,
  getStartup,
  selectSettingsPath,
  sendTestAlert,
  setStartup,
  updateSettings,
  type Capability,
  type SettingsPathPickerKind,
  type SettingsState,
  type StartupState
} from '../api';
import {
  append,
  el,
  errorState,
  icon,
  hasUnsavedEdits,
  inFlightGuard,
  mayRebuildOnRefresh,
  readOnlyNotice,
  setDirty,
  saveBlob,
  tableScroll,
  type ViewContext,
  workspace
} from '../dom';
import {
  createSettingsFormModel,
  patchSection,
  type FieldHandle,
  type SelectOption
} from './settingsFields';
import { errorMessage, inGameWarningBlocker, readApiFailure, readGameGate, type GameGate } from './viewSupport';

const IDENTITY_SUBJECT = 'change server identity settings';

function playerPolicyOptions(warningBlocked: boolean): SelectOption[] {
  return [
    { value: 'Postpone', label: 'Wait until empty' },
    { value: 'WarnThenRestart', label: 'Warn players, then restart', disabled: warningBlocked },
    { value: 'Force', label: 'Restart immediately' }
  ];
}

const WARNING_MINUTES_MIN = 1;
const WARNING_MINUTES_MAX = 60;
const WARNING_MINUTES_COUNT = 5;

type MessageTone = 'status' | 'alert';

function showMessage(output: HTMLElement, message: string, tone: MessageTone = 'status'): void {
  output.setAttribute('role', tone);
  output.textContent = message;
}

function passwordInputWithToggle(input: HTMLInputElement, name = 'server password'): HTMLElement {
  const toggle = el('button', { className: 'password-toggle', attrs: { 'aria-label': `Show ${name}` } });
  toggle.type = 'button';
  append(toggle, icon('eye'), icon('eye-off'));
  toggle.addEventListener('click', () => {
    const showing = input.type === 'password';
    input.type = showing ? 'text' : 'password';
    toggle.classList.toggle('password-toggle--visible', showing);
    toggle.setAttribute('aria-label', `${showing ? 'Hide' : 'Show'} ${name}`);
  });

  return el('div', { className: 'password-field' }, input, toggle);
}

function pathInputWithPicker(
  input: HTMLInputElement,
  label: string,
  kind: SettingsPathPickerKind,
  context: ViewContext,
  output: HTMLElement
): HTMLElement {
  const choose = el('button', { className: 'icon-button path-picker-button', attrs: { 'aria-label': `Choose ${label}`, title: `Choose ${label}` } });
  choose.type = 'button';
  choose.disabled = !context.csrfToken;
  append(choose, icon(kind === 'backupDirectory' ? 'folder-open' : 'file-text'));
  choose.addEventListener('click', () => {
    if (!context.csrfToken) {
      return;
    }

    inFlightGuard([choose], async () => {
      showMessage(output, `Choosing ${label}...`);
      try {
        const result = await selectSettingsPath(kind, context.csrfToken as string);
        input.value = result.path;
        // The form model tracks edits through input events, so a picked path counts as a change.
        input.dispatchEvent(new Event('input', { bubbles: true }));
        showMessage(output, `${label} selected.`);
      } catch (error) {
        showMessage(output, errorMessage(error, `${label} picker failed`), 'alert');
      }
    })();
  });

  return el('div', { className: 'path-picker-field' }, input, choose);
}

function capabilityTone(capability: Capability): string {
  return capability.available ? 'status-chip--ok' : 'status-chip--warn';
}

function capabilityName(capability: Capability): string {
  return capability.name.replace(/watchdog/gi, 'auto-restart');
}

function renderCapabilities(capabilities: Capability[]): HTMLElement {
  const table = el('table', { className: 'data-table diagnostics-table' });
  append(
    table,
    el(
      'thead',
      {},
      el(
        'tr',
        {},
        el('th', { text: 'Capability' }),
        el('th', { text: 'State' }),
        el('th', { text: 'Source' }),
        el('th', { text: 'Detail' })
      )
    ),
    el(
      'tbody',
      {},
      ...capabilities.map((capability) => el(
        'tr',
        {},
        el('th', { text: capabilityName(capability) }),
        el('td', {}, el('span', { className: `status-chip ${capabilityTone(capability)}`, text: capability.available ? 'Ready' : 'Unavailable' })),
        el('td', { text: capability.source }),
        el('td', { text: capability.reason })
      ))
    )
  );
  return tableScroll(table);
}

function renderReadOnlySummary(settings: SettingsState): HTMLElement {
  const summary = el('section', { className: 'settings-summary', attrs: { 'aria-label': 'Read-only paths' } });
  append(
    summary,
    el('div', {}, el('span', { text: 'Game' }), el('strong', { text: settings.operations.gameDirectory })),
    el('div', {}, el('span', { text: 'Launcher' }), el('strong', { text: settings.operations.gameLauncher })),
    el('div', {}, el('span', { text: 'WindrosePlus' }), el('strong', { text: settings.windrosePlus.baseUrl })),
    el('div', {}, el('span', { text: 'RCON' }), el('strong', { text: settings.windrosePlus.rconConfigured ? 'Configured' : 'Missing' })),
    el('div', {}, el('span', { text: 'Description' }), el('strong', { text: settings.gameServer.serverDescriptionPath }))
  );
  return summary;
}

// "" means the host's own time zone. A stored id the host no longer lists stays selectable so saving never rewrites it.
function timeZoneOptions(settings: SettingsState, current: string): SelectOption[] {
  const options: SelectOption[] = [
    { value: '', label: `Host time (${settings.hostTimeZoneId})` },
    ...settings.timeZones.map((zone) => ({ value: zone.id, label: zone.displayName }))
  ];
  if (current && !options.some((option) => option.value === current)) {
    options.push({ value: current, label: current });
  }

  return options;
}

function validateSteamAppId(value: string): string | null {
  return /^\d+$/.test(value) ? null : 'Steam app id must contain only digits.';
}

function validateWebhookUrl(value: string): string | null {
  return !value.trim() || /^https:\/\/\S+$/i.test(value.trim()) ? null : 'Webhook URL must start with https://.';
}

// Who may be told what: each alert can be turned off on its own.
const ALERT_KINDS = [
  ['serverDown', 'Server down'],
  ['operationFailed', 'Scheduled or automatic action failed'],
  ['backupFailed', 'Backup failed'],
  ['updateAvailable', 'Update available'],
  ['playerActivity', 'Players joining and leaving'],
  ['lowDisk', 'Low disk space']
] as const;

type SettingsFormHandle = {
  element: HTMLFormElement;
  // Save and what came of it, kept in view below the page while it scrolls.
  saveBar: HTMLElement;
  applyGate: (gate: GameGate) => void;
};

const SETTINGS_SECTIONS = [
  ['settings-server-identity', 'Server identity'],
  ['settings-operations', 'Operations'],
  ['settings-automation', 'Scheduled restart'],
  ['settings-backups', 'Backups'],
  ['settings-alerts', 'Alerts'],
  ['settings-wrsm', 'WRSM'],
  ['settings-diagnostics', 'Diagnostics']
] as const;

type SettingsSectionId = (typeof SETTINGS_SECTIONS)[number][0];

function settingsSection(id: SettingsSectionId, className: string, ...children: Array<Node | null>): HTMLElement {
  const title = SETTINGS_SECTIONS.find(([candidate]) => candidate === id)?.[1];
  return el('section', { className, attrs: { id, tabindex: '-1' } }, el('h3', { text: title }), ...children);
}

function renderSectionNav(root: HTMLElement): HTMLElement {
  const nav = el('nav', { className: 'settings-nav', attrs: { 'aria-label': 'Settings sections' } });
  for (const [id, title] of SETTINGS_SECTIONS) {
    const jump = el('button', { className: 'settings-nav__item', text: title, attrs: { type: 'button' } });
    jump.addEventListener('click', () => {
      const section = root.querySelector<HTMLElement>(`#${id}`);
      section?.scrollIntoView?.({ block: 'start' });
      section?.focus({ preventScroll: true });
    });
    append(nav, jump);
  }

  return nav;
}

function leadRow(handle: FieldHandle): HTMLElement {
  handle.row.classList.add('settings-row--lead');
  return handle.row;
}

let formSequence = 0;

function renderSettingsForm(
  settings: SettingsState,
  // Null when it could not be read; the field is then not offered.
  startup: StartupState | null,
  context: ViewContext,
  output: HTMLElement,
  initialGate: GameGate,
  // Called once a save went through, to load what the server now holds.
  onSaved: () => void
): SettingsFormHandle {
  const form = el('form', { className: 'settings-form', attrs: { id: `settings-form-${++formSequence}` } });
  // The form model validates inline and names each problem; native validation would block the submit with its own bubble.
  form.noValidate = true;
  const canWrite = context.csrfToken !== null;
  const save = el('button', { className: 'button button--primary', text: 'Save settings', attrs: { form: form.id } });
  save.type = 'submit';
  const unsaved = el('span', { className: 'settings-unsaved', text: 'Unsaved changes', attrs: { role: 'status' } });
  unsaved.hidden = true;
  const lockLine = el('p', { className: 'state state--readonly settings-lock', attrs: { role: 'status' } });
  lockLine.hidden = true;

  const model = createSettingsFormModel(() => {
    updateSaveState();
    // A message about the previous save or failure no longer describes the form once it changes.
    if (output.textContent) {
      showMessage(output, '');
    }
  });

  function updateSaveState(): void {
    const dirty = model.isDirty();
    setDirty(form, dirty);
    unsaved.hidden = !dirty;
    save.disabled = !canWrite || !dirty;
  }

  const identity: Array<FieldHandle> = [];
  const all: Array<FieldHandle> = [];
  const track = <C extends HTMLInputElement | HTMLSelectElement>(handle: FieldHandle<C>, isIdentity = false): FieldHandle<C> => {
    all.push(handle);
    if (isIdentity) {
      identity.push(handle);
    }

    return handle;
  };

  const game = settings.gameServer;
  const operations = settings.operations;
  const schedule = operations.scheduledRestart;
  const backups = settings.backups;

  const serverName = track(model.text({
    label: 'Server name',
    value: game.serverName,
    maxLength: 80,
    apply: (patch, value) => { patchSection.gameServer(patch).serverName = value; }
  }), true);
  const passwordProtected = track(model.checkbox({
    label: 'Password protected',
    ariaLabel: 'Server password protected',
    checked: game.isPasswordProtected,
    apply: (patch, value) => { patchSection.gameServer(patch).isPasswordProtected = value; }
  }), true);
  const password = track(model.text({
    label: 'Password',
    ariaLabel: 'Server password',
    type: 'password',
    value: game.password ?? '',
    maxLength: 128,
    autocomplete: 'new-password',
    placeholder: game.passwordConfigured ? 'Configured' : '',
    decorate: passwordInputWithToggle,
    apply: (patch, value) => { patchSection.gameServer(patch).password = value; }
  }), true);
  const maxPlayers = track(model.integer({
    label: 'Max players',
    ariaLabel: 'Max player count',
    value: game.maxPlayerCount || 8,
    min: 1,
    max: 128,
    apply: (patch, value) => { patchSection.gameServer(patch).maxPlayerCount = value; }
  }), true);
  const region = track(model.text({
    label: 'Region',
    ariaLabel: 'Server region',
    value: game.region,
    maxLength: 32,
    apply: (patch, value) => { patchSection.gameServer(patch).region = value; }
  }), true);
  const directPort = track(model.integer({
    label: 'Direct port',
    ariaLabel: 'Direct connection port',
    value: game.directConnectionPort || 7777,
    min: 1,
    max: 65535,
    apply: (patch, value) => { patchSection.gameServer(patch).directConnectionPort = value; }
  }), true);

  const steamCmdPath = track(model.text({
    label: 'SteamCMD path',
    value: operations.steamCmdPath,
    decorate: (input) => pathInputWithPicker(input, 'SteamCMD path', 'steamCmdPath', context, output),
    apply: (patch, value) => { patchSection.operations(patch).steamCmdPath = value; }
  }));
  const steamAppId = track(model.text({
    label: 'Steam app id',
    value: operations.steamAppId,
    validate: validateSteamAppId,
    apply: (patch, value) => { patchSection.operations(patch).steamAppId = value; }
  }));
  const stopTimeout = track(model.integer({
    label: 'Stop timeout (seconds)',
    name: 'Stop timeout',
    ariaLabel: 'Stop timeout seconds',
    value: operations.stopTimeoutSeconds,
    min: 10,
    max: 600,
    apply: (patch, value) => { patchSection.operations(patch).stopTimeoutSeconds = value; }
  }));
  const watchdogEnabled = track(model.checkbox({
    label: 'Auto restart',
    ariaLabel: 'Auto Restart enabled',
    checked: operations.watchdog.enabled,
    apply: (patch, value) => { patchSection.watchdog(patch).enabled = value; }
  }));
  const watchdogInterval = track(model.integer({
    label: 'Check interval (seconds)',
    name: 'Check interval',
    ariaLabel: 'Auto Restart interval',
    value: operations.watchdog.intervalSeconds,
    min: 5,
    max: 3600,
    apply: (patch, value) => { patchSection.watchdog(patch).intervalSeconds = value; }
  }));
  const watchdogMaxRestarts = track(model.integer({
    label: 'Max restarts',
    ariaLabel: 'Auto Restart max restarts',
    value: operations.watchdog.maxRestarts,
    min: 1,
    max: 20,
    apply: (patch, value) => { patchSection.watchdog(patch).maxRestarts = value; }
  }));
  const watchdogWindow = track(model.integer({
    label: 'Within (minutes)',
    name: 'Restart window',
    ariaLabel: 'Auto Restart window minutes',
    value: operations.watchdog.restartWindowMinutes,
    min: 1,
    max: 240,
    apply: (patch, value) => { patchSection.watchdog(patch).restartWindowMinutes = value; }
  }));

  const warningBlocker = inGameWarningBlocker(settings.diagnostics.capabilities);
  const scheduleEnabled = track(model.checkbox({
    label: 'Enabled',
    ariaLabel: 'Scheduled restart enabled',
    checked: schedule.enabled,
    apply: (patch, value) => { patchSection.scheduledRestart(patch).enabled = value; }
  }));
  const scheduleTime = track(model.time({
    label: 'Time',
    ariaLabel: 'Scheduled restart time',
    name: 'Restart time',
    value: schedule.timeOfDay,
    apply: (patch, value) => { patchSection.scheduledRestart(patch).timeOfDay = value; }
  }));
  const scheduleTimeZone = track(model.select({
    label: 'Time zone',
    ariaLabel: 'Scheduled restart time zone',
    value: schedule.timeZoneId,
    options: timeZoneOptions(settings, schedule.timeZoneId),
    apply: (patch, value) => { patchSection.scheduledRestart(patch).timeZoneId = value; }
  }));
  const scheduleUpdateFirst = track(model.checkbox({
    label: 'Update first',
    ariaLabel: 'Update before scheduled restart',
    checked: schedule.updateFirst,
    apply: (patch, value) => { patchSection.scheduledRestart(patch).updateFirst = value; }
  }));
  const schedulePolicy = track(model.select({
    label: 'When players are online',
    ariaLabel: 'Scheduled restart players online',
    value: schedule.whenPlayersOnline,
    options: playerPolicyOptions(warningBlocker !== null),
    onChange: (value) => syncPolicyFields(value),
    apply: (patch, value) => {
      patchSection.scheduledRestart(patch).whenPlayersOnline = value as typeof schedule.whenPlayersOnline;
    }
  }));
  const schedulePostpone = track(model.integer({
    label: 'Max wait (minutes)',
    name: 'Max wait',
    ariaLabel: 'Scheduled restart max wait minutes',
    value: schedule.maxPostponeMinutes,
    min: 0,
    max: 720,
    apply: (patch, value) => { patchSection.scheduledRestart(patch).maxPostponeMinutes = value; }
  }));
  const scheduleWarnings = track(model.minutesList({
    label: 'Warn at (minutes before)',
    name: 'Warning minutes',
    ariaLabel: 'Scheduled restart warning minutes',
    value: schedule.warningMinutes,
    min: WARNING_MINUTES_MIN,
    max: WARNING_MINUTES_MAX,
    maxCount: WARNING_MINUTES_COUNT,
    apply: (patch, value) => { patchSection.scheduledRestart(patch).warningMinutes = value; }
  }));

  // Without a way to message players a "warn" policy cannot warn anyone: the scheduler waits for an empty server
  // instead, so the wait setting applies and the warning minutes do not.
  const policyNote = el('p', { className: 'state state--readonly settings-policy-note' });
  policyNote.hidden = true;
  schedulePolicy.row.append(policyNote);

  function syncPolicyFields(policy: string): void {
    const warnsAsWait = warningBlocker !== null && policy === 'WarnThenRestart';
    schedulePostpone.setHidden(policy !== 'Postpone' && !warnsAsWait);
    scheduleWarnings.setHidden(policy !== 'WarnThenRestart' || warningBlocker !== null);
    if (warningBlocker === null) {
      policyNote.hidden = true;
      policyNote.textContent = '';
      return;
    }

    policyNote.hidden = false;
    policyNote.textContent = warnsAsWait
      ? `${warningBlocker} This schedule behaves as "Wait until empty".`
      : warningBlocker;
  }

  const backupDirectory = track(model.text({
    label: 'Directory',
    ariaLabel: 'Backup directory',
    value: backups.directory,
    decorate: (input) => pathInputWithPicker(input, 'backup directory', 'backupDirectory', context, output),
    apply: (patch, value) => { patchSection.backups(patch).directory = value; }
  }));
  const hourlyEnabled = track(model.checkbox({
    label: 'Hourly backup',
    ariaLabel: 'Hourly backup enabled',
    checked: backups.hourlyEnabled,
    apply: (patch, value) => { patchSection.backups(patch).hourlyEnabled = value; }
  }));
  const hourlyMinute = track(model.integer({
    label: 'Hourly minute',
    ariaLabel: 'Hourly backup minute',
    value: backups.hourlyMinute,
    min: 0,
    max: 59,
    apply: (patch, value) => { patchSection.backups(patch).hourlyMinute = value; }
  }));
  const dailyEnabled = track(model.checkbox({
    label: 'Daily backup',
    ariaLabel: 'Daily backup enabled',
    checked: backups.dailyEnabled,
    apply: (patch, value) => { patchSection.backups(patch).dailyEnabled = value; }
  }));
  const dailyTime = track(model.time({
    label: 'Daily time',
    ariaLabel: 'Daily backup time',
    name: 'Daily backup time',
    value: backups.dailyTimeOfDay,
    apply: (patch, value) => { patchSection.backups(patch).dailyTimeOfDay = value; }
  }));
  const backupTimeZone = track(model.select({
    label: 'Time zone',
    ariaLabel: 'Backup time zone',
    value: backups.timeZoneId,
    options: timeZoneOptions(settings, backups.timeZoneId),
    apply: (patch, value) => { patchSection.backups(patch).timeZoneId = value; }
  }));
  const hourlyKeep = track(model.integer({
    label: 'Keep hourly (0 = all)',
    name: 'Hourly backups kept',
    ariaLabel: 'Hourly backups kept',
    value: backups.hourlyKeep,
    min: 0,
    max: 1000,
    apply: (patch, value) => { patchSection.backups(patch).hourlyKeep = value; }
  }));
  const dailyKeep = track(model.integer({
    label: 'Keep daily (0 = all)',
    name: 'Daily backups kept',
    ariaLabel: 'Daily backups kept',
    value: backups.dailyKeep,
    min: 0,
    max: 1000,
    apply: (patch, value) => { patchSection.backups(patch).dailyKeep = value; }
  }));
  const safetyKeep = track(model.integer({
    label: 'Keep safety (0 = all)',
    name: 'Safety backups kept',
    ariaLabel: 'Safety backups kept',
    value: backups.safetyKeep,
    min: 0,
    max: 1000,
    apply: (patch, value) => { patchSection.backups(patch).safetyKeep = value; }
  }));

  syncPolicyFields(schedule.whenPlayersOnline);

  const alerts = settings.alerts;
  const alertsEnabled = track(model.checkbox({
    label: 'Enabled',
    ariaLabel: 'Alerts enabled',
    checked: alerts.enabled,
    apply: (patch, value) => { patchSection.alerts(patch).enabled = value; }
  }));
  const webhookUrl = track(model.text({
    label: 'Webhook URL',
    type: 'password',
    value: '',
    maxLength: 2048,
    autocomplete: 'off',
    placeholder: alerts.webhookConfigured ? 'Configured' : '',
    decorate: (input) => passwordInputWithToggle(input, 'webhook URL'),
    validate: validateWebhookUrl,
    apply: (patch, value) => { patchSection.alerts(patch).webhookUrl = value.trim(); }
  }));
  // Typing nothing keeps the saved address, so taking it away is its own choice. Alerts cannot stay on without one.
  const removeWebhook = track(model.checkbox({
    label: 'Remove saved webhook URL',
    checked: false,
    apply: (patch, value) => {
      const section = patchSection.alerts(patch);
      if (value && !section.webhookUrl) {
        section.webhookUrl = '';
        section.enabled = false;
      }
    }
  }));
  removeWebhook.setHidden(!alerts.webhookConfigured);
  const alertKinds = ALERT_KINDS.map(([key, label]) => track(model.checkbox({
    label,
    ariaLabel: `Alert: ${label}`,
    checked: alerts[key],
    apply: (patch, value) => { patchSection.alerts(patch)[key] = value; }
  })));
  const lowDiskGigabytes = track(model.integer({
    label: 'Low below (GB free)',
    name: 'Low disk limit',
    ariaLabel: 'Low disk limit in gigabytes',
    value: alerts.lowDiskGigabytes,
    min: 1,
    max: 1000,
    apply: (patch, value) => { patchSection.alerts(patch).lowDiskGigabytes = value; }
  }));
  const testAlert = el('button', { className: 'button button--small', text: 'Send test alert', attrs: { type: 'button' } });
  // The test goes to the saved address, so there has to be one.
  testAlert.disabled = !canWrite || !alerts.webhookConfigured;
  testAlert.addEventListener('click', inFlightGuard([testAlert], async () => {
    showMessage(output, 'Sending test alert...');
    const result = await sendTestAlert(context.csrfToken as string);
    showMessage(output, result.message);
  }, (error) => showMessage(output, readApiFailure(error)?.detail ?? errorMessage(error, 'Test alert failed'), 'alert')));

  const updateChecks = track(model.checkbox({
    label: 'Check for updates',
    checked: settings.updates.checkEnabled,
    apply: (patch, value) => { patchSection.updates(patch).checkEnabled = value; }
  }));
  const updateInterval = track(model.integer({
    label: 'Check every (hours)',
    name: 'Update check interval',
    ariaLabel: 'Update check interval hours',
    value: settings.updates.intervalHours,
    min: 1,
    max: 168,
    apply: (patch, value) => { patchSection.updates(patch).intervalHours = value; }
  }));
  // Not part of wrsm.json: Windows holds it, and it has its own request.
  let startupChange: boolean | null = null;
  const startAtSignIn = track(model.checkbox({
    label: 'Start at Windows sign-in',
    checked: startup?.enabled ?? false,
    apply: (_patch, value) => { startupChange = value; }
  }));
  startAtSignIn.setHidden(!startup?.supported);

  append(
    form,
    settingsSection('settings-server-identity', 'settings-group',
      lockLine,
      serverName.row,
      leadRow(passwordProtected),
      password.row,
      maxPlayers.row,
      region.row,
      directPort.row
    ),
    settingsSection('settings-operations', 'settings-group',
      steamCmdPath.row,
      steamAppId.row,
      stopTimeout.row,
      leadRow(watchdogEnabled),
      watchdogInterval.row,
      watchdogMaxRestarts.row,
      watchdogWindow.row
    ),
    settingsSection('settings-automation', 'settings-group',
      leadRow(scheduleEnabled),
      scheduleTime.row,
      scheduleTimeZone.row,
      scheduleUpdateFirst.row,
      schedulePolicy.row,
      schedulePostpone.row,
      scheduleWarnings.row
    ),
    settingsSection('settings-backups', 'settings-group',
      backupDirectory.row,
      leadRow(hourlyEnabled),
      hourlyMinute.row,
      hourlyKeep.row,
      leadRow(dailyEnabled),
      dailyTime.row,
      dailyKeep.row,
      backupTimeZone.row,
      safetyKeep.row
    ),
    settingsSection('settings-alerts', 'settings-group',
      leadRow(alertsEnabled),
      leadRow(webhookUrl),
      removeWebhook.row,
      ...alertKinds.map((handle) => handle.row),
      lowDiskGigabytes.row,
      testAlert
    ),
    settingsSection('settings-wrsm', 'settings-group',
      startAtSignIn.row,
      updateChecks.row,
      updateInterval.row
    )
  );
  const saveBar = el('div', { className: 'settings-actions' }, save, unsaved, output);

  function applyGate(gate: GameGate): void {
    lockLine.textContent = gate.message ?? '';
    lockLine.hidden = !gate.message;
    for (const handle of identity) {
      handle.control.disabled = !canWrite || gate.locked;
    }
  }

  for (const handle of all) {
    handle.control.disabled = !canWrite;
  }
  applyGate(initialGate);
  updateSaveState();

  const submit = inFlightGuard([save], async () => {
    const csrfToken = context.csrfToken;
    if (!csrfToken || !model.isDirty()) {
      return;
    }

    const invalid = model.validate();
    if (invalid) {
      showMessage(output, 'Fix the highlighted fields.', 'alert');
      invalid.focus();
      return;
    }

    showMessage(output, 'Saving settings...');
    try {
      startupChange = null;
      const patch = model.buildPatch();
      if (Object.keys(patch).length > 0) {
        await updateSettings(patch, csrfToken);
      }
      if (startupChange !== null) {
        await setStartup(startupChange, csrfToken);
      }
      showMessage(output, 'Settings saved.');
      onSaved();
    } catch (error) {
      const failure = readApiFailure(error);
      showMessage(output, failure?.detail ?? errorMessage(error, 'Settings save failed'), 'alert');
    }
  }, undefined, updateSaveState);

  form.addEventListener('submit', (event) => {
    event.preventDefault();
    submit();
  });

  return { element: form, saveBar, applyGate };
}

function diagnosticsDownload(output: HTMLElement): HTMLButtonElement {
  const download = el('button', { className: 'button button--small', text: 'Download diagnostics', attrs: { type: 'button' } });
  download.addEventListener('click', inFlightGuard([download], async () => {
    showMessage(output, 'Collecting diagnostics...');
    const bundle = await getDiagnosticsBundle();
    saveBlob(bundle.content, bundle.fileName);
    showMessage(output, `${bundle.fileName} downloaded.`);
  }, (error) => showMessage(output, errorMessage(error, 'Diagnostics download failed'), 'alert')));
  return download;
}

export async function renderSettingsView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('Settings');
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  let form: SettingsFormHandle | null = null;
  let refreshToken = 0;
  let gateToken = 0;

  // The game can start or stop while this view sits cached, so the identity lock is re-read whenever it is shown again.
  async function refreshGate(): Promise<void> {
    const token = ++gateToken;
    const gate = await readGameGate(IDENTITY_SUBJECT);
    if (token === gateToken) {
      form?.applyGate(gate);
    }
  }

  async function refreshSettings(): Promise<void> {
    const token = ++refreshToken;
    try {
      const [settings, gate, startup] = await Promise.all([
        getSettings(),
        readGameGate(IDENTITY_SUBJECT),
        getStartup().catch(() => null)
      ]);
      if (token !== refreshToken) {
        return;
      }

      form = renderSettingsForm(settings, startup, context, output, gate, () => context.refresh(root));
      const children = [
        readOnlyNotice(context.csrfToken, 'Write access is not available for settings.'),
        el(
          'div',
          { className: 'settings-layout' },
          renderSectionNav(root),
          el(
            'div',
            { className: 'settings-content' },
            renderReadOnlySummary(settings),
            form.element,
            settingsSection('settings-diagnostics', 'settings-diagnostics', diagnosticsDownload(output)),
            renderCapabilities(settings.diagnostics.capabilities)
          )
        ),
        form.saveBar
      ].filter((child): child is HTMLElement => child !== null);
      root.replaceChildren(...children);
      // The shell draws icons when it mounts a view; a form that was rebuilt afterwards has to ask.
      root.dispatchEvent(new CustomEvent('wrsm:icons-needed', { bubbles: true }));
    } catch (error) {
      if (token === refreshToken) {
        form = null;
        root.replaceChildren(errorState(errorMessage(error, 'Settings unavailable')));
      }
    }
  }

  // A refresh the form did not ask for (its own save does) does not rebuild it while it holds unsaved edits.
  root.addEventListener('wrsm:view-refresh', (event) => {
    if (mayRebuildOnRefresh(event, root)) {
      void refreshSettings();
    }
  });
  // Settings change elsewhere while the view sits cached; an untouched form is reloaded when it is shown again.
  root.addEventListener('wrsm:view-resume', () => {
    if (form && hasUnsavedEdits(root)) {
      void refreshGate();
      return;
    }

    void refreshSettings();
  });

  await refreshSettings();
  return root;
}

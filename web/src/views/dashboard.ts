import {
  getServerState,
  getSettings,
  getStatus,
  getServerMetrics,
  getBackups,
  type BackupsState,
  type ServerMetrics,
  restartServer,
  setWatchdog,
  startServer,
  stopServer,
  updateServer,
  type ManagedProcess,
  type ServerOperation,
  type ServerState,
  type SettingsState,
  type WindroseStatus
} from '../api';
import { append, el, emptyState, errorState, icon, inFlightGuard, readOnlyNotice, type ViewContext } from '../dom';

const DASHBOARD_REFRESH_MS = 5000;
const METRIC_HISTORY_LIMIT = 18;

type MetricHistory = {
  cpu: number[];
  ram: number[];
  disk: number[];
};

function valueText(value: unknown, fallback = 'Unknown'): string {
  if (value === null || value === undefined || value === '') {
    return fallback;
  }
  return String(value);
}

function processSummary(process: ManagedProcess): string {
  const pid = process.processId === null ? 'no process id' : `pid ${process.processId}`;
  const detail = process.detail ? `, ${process.detail}` : '';
  return `${valueText(process.state)} (${pid}${detail})`;
}

function operationSummary(operation: ServerOperation): string {
  const finished = operation.finishedAt ? `finished ${operation.finishedAt}` : 'in progress';
  return `${valueText(operation.kind)} / ${valueText(operation.phase)} by ${valueText(operation.actor)} (${finished})`;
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
    control.setAttribute('aria-label', `${control.textContent || 'Control'}: ${state.reason}`);
  }
}

function button(label: string, state: ControlState): HTMLButtonElement {
  const control = el('button', { className: 'button', text: label });
  control.type = 'button';
  setDisabledReason(control, state);
  return control;
}

function statusBadge(label: string, value: string, tone: 'ok' | 'warn' | 'neutral' = 'neutral'): HTMLElement {
  const badge = el('div', { className: `metric-badge metric-badge--${tone}` });
  append(badge, el('span', { text: label }), el('strong', { text: value }));
  return badge;
}

function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) {
    return 'Unknown';
  }

  const gib = bytes / 1024 / 1024 / 1024;
  if (gib >= 1) {
    return `${gib.toFixed(1)} GB`;
  }

  return `${(bytes / 1024 / 1024).toFixed(0)} MB`;
}

function clampPercent(value: number): number {
  if (!Number.isFinite(value)) {
    return 0;
  }

  return Math.max(0, Math.min(100, value));
}

function rememberMetric(history: number[], value: number): void {
  history.push(clampPercent(value));
  while (history.length > METRIC_HISTORY_LIMIT) {
    history.shift();
  }
}

function renderMetricChart(label: string, value: string, meta: string, percent: number, history: number[]): HTMLElement {
  const root = el('div', { className: 'metric-chart' });
  const heading = el('div', { className: 'metric-chart__heading' });
  append(heading, el('span', { text: label }), el('strong', { text: value }));

  const track = el('div', { className: 'metric-chart__track', attrs: { 'aria-hidden': 'true' } });
  const fill = el('span');
  fill.style.width = `${clampPercent(percent)}%`;
  append(track, fill);

  const spark = el('div', { className: 'metric-chart__spark', attrs: { 'aria-hidden': 'true' } });
  const points = history.length === 0 ? [clampPercent(percent)] : history;
  append(
    spark,
    ...points.map((point) => {
      const bar = el('span');
      bar.style.height = `${Math.max(8, clampPercent(point))}%`;
      return bar;
    })
  );

  append(root, heading, track, el('span', { className: 'metric-chart__meta', text: meta }), spark);
  return root;
}

function renderMetricsPanel(metrics: ServerMetrics | null, history: MetricHistory): HTMLElement {
  const panel = el('section', { className: 'metrics-panel', attrs: { 'aria-label': 'Host metrics' } });
  if (!metrics) {
    append(panel, statusBadge('Host metrics', 'Unavailable', 'warn'));
    return panel;
  }

  const ramPercent = metrics.host.ramTotalBytes > 0
    ? metrics.host.ramUsedBytes * 100 / metrics.host.ramTotalBytes
    : 0;
  const diskUsedBytes = Math.max(0, metrics.host.diskTotalBytes - metrics.host.diskFreeBytes);
  const diskPercent = metrics.host.diskTotalBytes > 0
    ? diskUsedBytes * 100 / metrics.host.diskTotalBytes
    : 0;

  rememberMetric(history.cpu, metrics.host.cpuPercent);
  rememberMetric(history.ram, ramPercent);
  rememberMetric(history.disk, diskPercent);

  append(
    panel,
    renderMetricChart('CPU', `${clampPercent(metrics.host.cpuPercent).toFixed(1)}%`, 'Host processor', metrics.host.cpuPercent, history.cpu),
    renderMetricChart('Memory', `${formatBytes(metrics.host.ramUsedBytes)} / ${formatBytes(metrics.host.ramTotalBytes)}`, 'Installed host RAM', ramPercent, history.ram),
    renderMetricChart('Disk', `${formatBytes(metrics.host.diskFreeBytes)} free`, `${metrics.host.diskRoot || 'Install drive'} / ${formatBytes(metrics.host.diskTotalBytes)}`, diskPercent, history.disk)
  );
  return panel;
}

function panelAction(label: string, focusId: string, context: ViewContext): HTMLButtonElement {
  const control = el('button', { className: 'panel-action', attrs: { 'aria-label': label, title: label } });
  control.type = 'button';
  control.addEventListener('click', () => context.navigate?.('settings', focusId));
  append(control, icon('settings'));
  return control;
}

async function runOperation(
  action: () => Promise<ServerOperation | { enabled: boolean; mode: unknown }>,
  output: HTMLElement,
  refresh: () => void
): Promise<void> {
  output.textContent = 'Sending request...';
  try {
    const result = await action();
    if ('message' in result) {
      output.textContent = result.message || operationSummary(result);
    } else {
      output.textContent = `Auto Restart ${result.enabled ? 'enabled' : 'disabled'} (${valueText(result.mode)})`;
    }
    refresh();
  } catch (error) {
    output.textContent = error instanceof Error ? error.message : 'Request failed';
  }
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
  const panel = el('section', { className: 'schedule-panel', attrs: { 'aria-label': 'Automation schedule' } });
  const restart = settings.operations.scheduledRestart;
  const backups = settings.backups;
  append(
    panel,
    statusBadge('Restart', restart.enabled ? `${restart.timeOfDay} update` : 'Off', restart.enabled ? 'ok' : 'warn'),
    statusBadge(
      'Hourly backup',
      backupScheduleText(backups.hourlyEnabled, `:${String(backups.hourlyMinute).padStart(2, '0')}`, backupsState),
      backupScheduleTone(backups.hourlyEnabled, backupsState)
    ),
    statusBadge(
      'Daily backup',
      backupScheduleText(backups.dailyEnabled, backups.dailyTimeOfDay, backupsState),
      backupScheduleTone(backups.dailyEnabled, backupsState)
    )
  );
  return panel;
}

function renderServerIdentity(settings: SettingsState, status: WindroseStatus | null, context: ViewContext): HTMLElement {
  const serverName = valueText(status?.serverName || settings.gameServer.serverName, 'Unnamed server');
  const currentPlayers = status?.players?.length ?? 0;
  const maxPlayers = settings.gameServer.maxPlayerCount > 0 ? String(settings.gameServer.maxPlayerCount) : '?';
  const access = settings.gameServer.isPasswordProtected ? 'Protected' : 'Open';
  const invite = valueText(settings.gameServer.inviteCode, 'No invite');
  const region = valueText(settings.gameServer.region, 'Any region');
  const panel = el('section', { className: 'identity-panel', attrs: { 'aria-label': 'Server identity' } });
  append(
    panel,
    panelAction('Edit server identity settings', 'settings-server-identity', context),
    statusBadge('Server', serverName, 'neutral'),
    statusBadge('Players', `${currentPlayers}/${maxPlayers} players`, 'ok'),
    statusBadge('Access', access, settings.gameServer.isPasswordProtected ? 'warn' : 'ok'),
    statusBadge('Invite', invite, 'neutral'),
    statusBadge('Region', region, 'neutral')
  );
  return panel;
}

function renderState(
  root: HTMLElement,
  state: ServerState,
  settings: SettingsState,
  status: WindroseStatus | null,
  backups: BackupsState | null,
  metrics: ServerMetrics | null,
  history: MetricHistory,
  updateBeforeRestart: boolean,
  setUpdateBeforeRestart: (value: boolean) => void,
  context: ViewContext
): void {
  const gameState = normalizedState(state.game.state);
  const canStart = ['stopped', 'failed', 'unknown'].includes(gameState);
  const canStop = ['running', 'starting'].includes(gameState);
  const canRestart = ['running', 'failed'].includes(gameState);
  const canUpdate = state.maintenanceMode && ['stopped', 'failed', 'unknown'].includes(gameState);
  const startState = controlState(canStart, 'Game is already running.', context.csrfToken, state.activeOperation);
  const stopState = controlState(canStop, 'Game is not running.', context.csrfToken, state.activeOperation);
  const restartState = controlState(canRestart, 'Game must be running or failed before restart.', context.csrfToken, state.activeOperation);
  const updateState = controlState(canUpdate, 'Stop the game or enter maintenance before updating.', context.csrfToken, state.activeOperation);
  const watchdogState = controlState(true, '', context.csrfToken, state.activeOperation);
  const statusStrip = el('section', { className: 'status-strip', attrs: { 'aria-label': 'Server state' } });
  append(
    statusStrip,
    statusBadge('Game', processSummary(state.game), canStop ? 'ok' : 'warn'),
    statusBadge('Auto Restart', state.watchdogEnabled ? 'Enabled' : 'Off', state.watchdogEnabled ? 'ok' : 'warn'),
    statusBadge('Operation', state.activeOperation ? operationSummary(state.activeOperation) : 'Idle', state.activeOperation ? 'warn' : 'neutral')
  );

  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  const controls = el('div', { className: 'control-bar' });
  const updateFirstLabel = el('label', { className: 'check-control' });
  const updateFirst = el('input');
  updateFirst.type = 'checkbox';
  updateFirst.checked = updateBeforeRestart;
  updateFirst.addEventListener('change', () => {
    setUpdateBeforeRestart(updateFirst.checked);
  });
  setDisabledReason(updateFirst, restartState);
  append(updateFirstLabel, updateFirst, el('span', { text: 'Update before restart' }));

  const startButton = button('Start', startState);
  const stopButton = button('Stop', stopState);
  const restartButton = button('Restart', restartState);
  const updateButton = button('Update', updateState);
  const watchdogButton = button(state.watchdogEnabled ? 'Disable Auto Restart' : 'Enable Auto Restart', watchdogState);
  const guardedControls = [startButton, stopButton, restartButton, updateButton, watchdogButton, updateFirst];
  startButton.addEventListener('click', inFlightGuard(guardedControls, async () => {
    if (context.csrfToken) {
      await runOperation(() => startServer(context.csrfToken as string), output, context.refresh);
    }
  }));
  stopButton.addEventListener('click', inFlightGuard(guardedControls, async () => {
    if (context.csrfToken) {
      await runOperation(() => stopServer(context.csrfToken as string), output, context.refresh);
    }
  }));
  restartButton.addEventListener('click', inFlightGuard(guardedControls, async () => {
    if (context.csrfToken) {
      await runOperation(() => restartServer(context.csrfToken as string, updateFirst.checked), output, context.refresh);
    }
  }));
  updateButton.addEventListener('click', inFlightGuard(guardedControls, async () => {
    if (context.csrfToken) {
      await runOperation(() => updateServer(context.csrfToken as string, false), output, context.refresh);
    }
  }));
  watchdogButton.addEventListener('click', inFlightGuard(guardedControls, async () => {
    if (context.csrfToken) {
      await runOperation(() => setWatchdog(context.csrfToken as string, !state.watchdogEnabled), output, context.refresh);
    }
  }));

  append(
    controls,
    startButton,
    stopButton,
    restartButton,
    updateButton,
    updateFirstLabel,
    watchdogButton
  );

  const operationLog = el('div', { className: 'log-list', attrs: { 'aria-label': 'Operation log' } });
  if (state.operationLog.length === 0) {
    append(operationLog, emptyState('No operation log entries.'));
  } else {
    append(operationLog, ...state.operationLog.map((entry) => el('p', { text: entry })));
  }

  const notice = readOnlyNotice(context.csrfToken, 'Write access is not available for this browser session.');
  append(root, renderServerIdentity(settings, status, context), renderMetricsPanel(metrics, history), statusStrip, renderSchedule(settings, backups), controls, notice, output, el('h3', { text: 'Operation log' }), operationLog);
}

export async function renderDashboardView(context: ViewContext): Promise<HTMLElement> {
  const root = el('section', { className: 'dashboard-view', attrs: { 'aria-label': 'Server overview' } });
  let timer: number | null = null;
  let refreshToken = 0;
  let updateBeforeRestart: boolean | null = null;
  const metricHistory: MetricHistory = { cpu: [], ram: [], disk: [] };

  async function refreshDashboard(): Promise<void> {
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
    const [state, settings, backupsResult, metricsResult] = await Promise.all([
      getServerState(),
      getSettings(),
      getBackups().then((backups) => backups).catch(() => null),
      getServerMetrics().then((metrics) => metrics).catch(() => null)
    ]);
    if (token !== refreshToken) {
      return;
    }
    renderDashboardSnapshot(state, settings, statusSettled ? statusValue : null, backupsResult, metricsResult);

    if (!statusSettled) {
      void statusPromise.then((statusResult) => {
        if (statusResult && token === refreshToken && root.isConnected) {
          renderDashboardSnapshot(state, settings, statusResult, backupsResult, metricsResult);
        }
      });
    }
  }

  function renderDashboardSnapshot(
    state: ServerState,
    settings: SettingsState,
    statusResult: WindroseStatus | null,
    backupsResult: BackupsState | null,
    metricsResult: ServerMetrics | null
  ): void {
    updateBeforeRestart ??= settings.operations.scheduledRestart.updateFirst;
    root.replaceChildren();
    renderState(
      root,
      state,
      settings,
      statusResult,
      backupsResult,
      metricsResult,
      metricHistory,
      updateBeforeRestart,
      (value) => {
        updateBeforeRestart = value;
      },
      context
    );
    root.dispatchEvent(new CustomEvent('wrsm:icons-needed', { bubbles: true }));
  }

  function stopTimer(): void {
    if (timer !== null) {
      globalThis.clearInterval(timer);
      timer = null;
    }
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

      void refreshDashboard().catch((error: unknown) => {
        if (root.childElementCount === 0) {
          append(root, errorState(error instanceof Error ? error.message : 'Server state unavailable'));
        }
      });
    }, DASHBOARD_REFRESH_MS);
  }

  root.addEventListener('wrsm:view-pause', stopTimer);
  root.addEventListener('wrsm:view-activate', startTimer);
  root.addEventListener('wrsm:view-resume', () => {
    startTimer();
    void refreshDashboard().catch((error: unknown) => {
      if (root.childElementCount === 0) {
        append(root, errorState(error instanceof Error ? error.message : 'Server state unavailable'));
      }
    });
  });
  root.addEventListener('wrsm:view-refresh', () => {
    void refreshDashboard().catch((error: unknown) => {
      if (root.childElementCount === 0) {
        append(root, errorState(error instanceof Error ? error.message : 'Server state unavailable'));
      }
    });
  });

  try {
    await refreshDashboard();
    startTimer();
  } catch (error) {
    append(root, errorState(error instanceof Error ? error.message : 'Server state unavailable'));
  }

  return root;
}

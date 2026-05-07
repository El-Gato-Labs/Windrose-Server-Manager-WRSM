import {
  activateServer,
  getServers,
  openServerFolder,
  registerServer,
  removeServer,
  selectServerFolder,
  setServerAutoStart,
  type ManagedProcess,
  type ServerCard,
  type ServerInventory,
  type ServerRegistrationMode
} from '../api';
import { append, el, emptyState, errorState, icon, inFlightGuard, readOnlyNotice, type ViewContext } from '../dom';

const SERVERS_REFRESH_MS = 5000;

function valueText(value: unknown, fallback = 'Unknown'): string {
  if (value === null || value === undefined || value === '') {
    return fallback;
  }

  return String(value);
}

function processText(process: ManagedProcess): string {
  const pid = process.processId === null ? '' : `, pid ${process.processId}`;
  return `${valueText(process.state)}${pid}`;
}

function stateTone(process: ManagedProcess): 'ok' | 'warn' | 'neutral' {
  const state = String(process.state).toLowerCase();
  if (state === 'running') {
    return 'ok';
  }

  if (state === 'stopped' || state === 'unknown') {
    return 'neutral';
  }

  return 'warn';
}

function windrosePlusText(server: ServerCard): string {
  if (!server.windrosePlusActive) {
    return 'Not configured';
  }

  return String(server.windrosePlusDashboard.state).toLowerCase() === 'unknown'
    ? 'Configured'
    : processText(server.windrosePlusDashboard);
}

function windrosePlusTone(server: ServerCard): 'ok' | 'warn' | 'neutral' {
  if (!server.windrosePlusActive) {
    return 'warn';
  }

  return String(server.windrosePlusDashboard.state).toLowerCase() === 'unknown'
    ? 'ok'
    : stateTone(server.windrosePlusDashboard);
}

function badge(label: string, value: string, tone: 'ok' | 'warn' | 'neutral' = 'neutral'): HTMLElement {
  const root = el('div', { className: `metric-badge metric-badge--${tone}` });
  append(root, el('span', { text: label }), el('strong', { text: value }));
  return root;
}

function iconButton(label: string, iconName: string): HTMLButtonElement {
  const control = el('button', { className: 'button button--icon', attrs: { title: label, 'aria-label': label } });
  control.type = 'button';
  append(control, icon(iconName), el('span', { text: label }));
  return control;
}

function iconOnlyButton(label: string, iconName: string, className = ''): HTMLButtonElement {
  const control = el('button', {
    className: `icon-button${className ? ` ${className}` : ''}`,
    attrs: { title: label, 'aria-label': label }
  });
  control.type = 'button';
  append(control, icon(iconName));
  return control;
}

function isRunning(process: ManagedProcess): boolean {
  return String(process.state).toLowerCase() === 'running';
}

function renderRegistrationPanel(context: ViewContext, output: HTMLElement): HTMLElement {
  const form = el('form', { className: 'server-registration', attrs: { 'aria-label': 'Server registration' } });
  const adopt = iconButton('Adopt existing', 'folder-open');
  const install = iconButton('Install with SteamCMD', 'package');
  const guarded = [adopt, install];
  const canWrite = context.csrfToken !== null;
  adopt.disabled = !canWrite;
  install.disabled = !canWrite;

  async function submit(mode: ServerRegistrationMode): Promise<void> {
    if (!context.csrfToken) {
      return;
    }

    output.textContent = 'Choose a folder...';
    output.hidden = false;
    const selection = await selectServerFolder(mode, context.csrfToken);
    output.textContent = mode === 'install' ? 'Installing server...' : 'Registering server...';
    const result = await registerServer({
      installDir: selection.path,
      mode,
      activate: true
    }, context.csrfToken);
    const operationMessage = result.operation ? ` ${String(result.operation.message)}` : '';
    output.textContent = mode === 'install' ? `SteamCMD update finished.${operationMessage}` : '';
    output.hidden = mode === 'adopt';
    context.setActiveServerName?.(result.inventory.servers.find((server) => server.isActive)?.name ?? null);
    context.refresh();
  }

  form.addEventListener('submit', (event) => {
    event.preventDefault();
  });
  adopt.addEventListener('click', inFlightGuard(guarded, async () => submit('adopt')));
  install.addEventListener('click', inFlightGuard(guarded, async () => submit('install')));
  append(form, adopt, install);
  return form;
}

function renderServerCard(server: ServerCard, context: ViewContext, output: HTMLElement): HTMLElement {
  const card = el('article', { className: `server-card${server.isActive ? ' server-card--active' : ''}` });
  const heading = el('div', { className: 'server-card__heading' });
  const title = el('div', { className: 'server-card__title' });
  append(title, el('strong', { text: server.name }), el('span', { text: server.installDir || 'No install folder configured' }));

  const remove = iconOnlyButton('Remove from WRSM', 'trash-2', 'icon-button--danger server-card__remove');
  append(heading, title, remove);

  const metrics = el('div', { className: 'server-card__metrics' });
  append(
    metrics,
    badge('Game', processText(server.game), stateTone(server.game)),
    badge('Windrose+', windrosePlusText(server), windrosePlusTone(server)),
    badge('RCON', server.rconConfigured ? 'Configured' : 'Missing', server.rconConfigured ? 'ok' : 'warn'),
    badge('Folder', server.installDirectoryExists ? 'Found' : 'Missing', server.installDirectoryExists ? 'ok' : 'warn')
  );

  const controls = el('div', { className: 'server-card__actions' });
  const guarded: Array<HTMLButtonElement | HTMLInputElement> = [];
  const canWrite = context.csrfToken !== null;
  const activate = iconButton(server.isActive ? 'Selected' : 'Select', 'check-circle');
  activate.setAttribute('aria-label', server.isActive ? 'Selected server' : 'Select server');
  const openFolder = iconOnlyButton('Open folder', 'folder-open');
  const map = iconOnlyButton('Live map', 'map');
  const quickActions = el('div', { className: 'server-card__quick-actions' });
  const autoStartLabel = el('label', { className: 'check-control' });
  const autoStart = el('input');
  autoStart.type = 'checkbox';
  autoStart.checked = server.autoStartOnAppLaunch;
  append(autoStartLabel, autoStart, el('span', { text: 'Auto-start' }));
  guarded.push(activate, openFolder, map, remove, autoStart);

  activate.disabled = !canWrite || server.isActive;
  openFolder.disabled = !canWrite || !server.installDirectoryExists;
  autoStart.disabled = !canWrite;
  map.disabled = !canWrite && !server.isActive;
  remove.disabled = !canWrite || isRunning(server.game);

  activate.addEventListener('click', inFlightGuard(guarded, async () => {
    if (!context.csrfToken) {
      return;
    }

    const inventory = await activateServer(server.id, context.csrfToken);
    output.hidden = true;
    context.setActiveServerName?.(inventory.servers.find((candidate) => candidate.isActive)?.name ?? null);
    context.refresh();
  }));

  openFolder.addEventListener('click', inFlightGuard(guarded, async () => {
    if (!context.csrfToken) {
      return;
    }

    output.hidden = true;
    await openServerFolder(server.id, context.csrfToken);
  }));

  autoStart.addEventListener('change', inFlightGuard(guarded, async () => {
    if (!context.csrfToken) {
      autoStart.checked = server.autoStartOnAppLaunch;
      return;
    }

    const next = autoStart.checked;
    output.textContent = next ? 'Enabling auto-start...' : 'Disabling auto-start...';
    output.hidden = false;
    await setServerAutoStart(server.id, next, context.csrfToken);
    output.textContent = next ? 'Auto-start enabled.' : 'Auto-start disabled.';
    context.refresh();
  }));

  remove.addEventListener('click', inFlightGuard(guarded, async () => {
    if (!context.csrfToken) {
      return;
    }

    const confirmed = window.confirm(`Remove ${server.name} from WRSM? Server files will stay on disk.`);
    if (!confirmed) {
      return;
    }

    output.textContent = 'Removing server...';
    output.hidden = false;
    const inventory = await removeServer(server.id, context.csrfToken);
    output.textContent = 'Server removed from WRSM.';
    context.setActiveServerName?.(inventory.servers.find((candidate) => candidate.isActive)?.name ?? null);
    context.refresh();
  }));

  map.addEventListener('click', inFlightGuard(guarded, async () => {
    if (context.csrfToken && !server.isActive) {
      const inventory = await activateServer(server.id, context.csrfToken);
      context.setActiveServerName?.(inventory.servers.find((candidate) => candidate.isActive)?.name ?? null);
    }

    context.navigate?.('map');
  }));
  append(quickActions, openFolder, map);
  append(controls, activate, quickActions, autoStartLabel);
  append(card, heading, metrics, controls);
  return card;
}

function renderInventory(root: HTMLElement, inventory: ServerInventory, context: ViewContext): void {
  root.replaceChildren();
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  output.hidden = true;
  const notice = readOnlyNotice(context.csrfToken, 'Write access is not available for this browser session.');
  const activeServer = inventory.servers.find((server) => server.id === inventory.activeServerId || server.isActive);
  context.setActiveServerName?.(activeServer?.name ?? null);
  const list = el('section', { className: 'server-card-list', attrs: { 'aria-label': 'Servers' } });

  if (inventory.servers.length === 0) {
    append(list, emptyState('No servers registered.'));
  } else {
    append(list, ...inventory.servers.map((server) => renderServerCard(server, context, output)));
  }

  append(root, notice, renderRegistrationPanel(context, output), list, output);
  root.dispatchEvent(new CustomEvent('wrsm:icons-needed', { bubbles: true }));
}

export async function renderServersView(context: ViewContext): Promise<HTMLElement> {
  const root = el('section', { className: 'servers-view', attrs: { 'aria-label': 'Servers' } });
  let timer: number | null = null;
  let refreshToken = 0;

  async function refreshServers(): Promise<void> {
    const token = ++refreshToken;
    const inventory = await getServers();
    if (token !== refreshToken) {
      return;
    }

    renderInventory(root, inventory, context);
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

      void refreshServers().catch((error: unknown) => {
        if (root.childElementCount === 0) {
          append(root, errorState(error instanceof Error ? error.message : 'Servers unavailable'));
        }
      });
    }, SERVERS_REFRESH_MS);
  }

  root.addEventListener('wrsm:view-pause', stopTimer);
  root.addEventListener('wrsm:view-activate', startTimer);
  root.addEventListener('wrsm:view-resume', () => {
    startTimer();
    void refreshServers().catch((error: unknown) => {
      if (root.childElementCount === 0) {
        append(root, errorState(error instanceof Error ? error.message : 'Servers unavailable'));
      }
    });
  });
  root.addEventListener('wrsm:view-refresh', () => {
    void refreshServers().catch((error: unknown) => {
      if (root.childElementCount === 0) {
        append(root, errorState(error instanceof Error ? error.message : 'Servers unavailable'));
      }
    });
  });

  try {
    await refreshServers();
    startTimer();
  } catch (error) {
    append(root, errorState(error instanceof Error ? error.message : 'Servers unavailable'));
  }

  return root;
}

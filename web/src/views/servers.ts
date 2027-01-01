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
  type ServerRegistrationMode,
  type ServerRegistrationResponse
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
import { captureServerGuard, confirmAction } from '../confirmDialog';
import { createUpdateGate } from '../patch';
import { createRefreshNotice, errorMessage, showOutcome } from './viewSupport';

const SERVERS_REFRESH_MS = 5000;

type GatedControl = {
  control: HTMLButtonElement | HTMLInputElement;
  // Whether the control would be usable if nothing were in flight and the inventory were current.
  enabled: () => boolean;
};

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

function iconButton(label: string, iconName: string, focusKey: string): HTMLButtonElement {
  const control = el('button', {
    className: 'button button--icon',
    attrs: { title: label, 'aria-label': label, 'data-focus-key': focusKey }
  });
  control.type = 'button';
  append(control, icon(iconName), el('span', { text: label }));
  return control;
}

function iconOnlyButton(label: string, iconName: string, focusKey: string, className = ''): HTMLButtonElement {
  const control = el('button', {
    className: `icon-button${className ? ` ${className}` : ''}`,
    attrs: { title: label, 'aria-label': label, 'data-focus-key': focusKey }
  });
  control.type = 'button';
  append(control, icon(iconName));
  return control;
}

function isRunning(process: ManagedProcess): boolean {
  return String(process.state).toLowerCase() === 'running';
}

function activeServerOf(inventory: ServerInventory): ServerCard | undefined {
  return inventory.servers.find((server) => server.id === inventory.activeServerId || server.isActive);
}

export async function renderServersView(context: ViewContext): Promise<HTMLElement> {
  const root = el('section', { className: 'servers-view', attrs: { 'aria-label': 'Servers' } });
  // Everything below survives a rebuild of the cards: the result line is created once and re-appended, so an outcome
  // (a refused switch, a finished install) is never written into a node the next poll has already thrown away.
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  output.hidden = true;
  const notice = createRefreshNotice('Servers');
  const updateGate = createUpdateGate(root);
  const content = el('div', { className: 'servers-content' });
  const gated: GatedControl[] = [];
  let timer: number | null = null;
  let refreshToken = 0;
  // The active server and the inventory the cards were last built from; null until the first inventory is shown.
  let activeServerId: string | null = null;
  let renderedSignature: string | null = null;

  const runner = createExclusiveRunner(root, applyControls);
  append(root, notice.element, content, output);

  // One place decides every control's state: a request in flight or an unreadable inventory locks them all, so a
  // card rebuilt by a poll can never come back enabled in the middle of a request.
  function applyControls(): void {
    const locked = runner.isBusy() || notice.isFailing();
    for (const { control, enabled } of gated) {
      control.disabled = locked || !enabled();
    }
  }

  function gate<C extends HTMLButtonElement | HTMLInputElement>(control: C, enabled: () => boolean): C {
    gated.push({ control, enabled });
    return control;
  }

  function guardAction(action: () => Promise<void>, onError?: () => void): () => void {
    return runner.guard(action, (error) => {
      onError?.();
      showOutcome(output, errorMessage(error, 'Request failed'), true);
      // A request that failed or was dropped may still have been carried out (a switch, a removal, an install that
      // activated its server), so the inventory is read again to find out. The failure itself stays on screen.
      void refreshServers();
    });
  }

  function clearOutput(): void {
    output.textContent = '';
    output.hidden = true;
    output.setAttribute('role', 'status');
    output.classList.remove('action-output--error');
  }

  // The selected server changed, so no cached view may keep data from the previous one. This view stays cached and
  // refreshes in place, which keeps its own result line.
  function announceServerChange(inventory: ServerInventory): void {
    if (context.serverChanged) {
      context.serverChanged({ keep: root, activeServerId: inventory.activeServerId });
      return;
    }

    context.refresh(root);
  }

  // An inventory a request just returned is newer than any poll still on its way.
  function showResponse(inventory: ServerInventory): void {
    refreshToken += 1;
    showInventory(inventory, false);
  }

  function buildRegistration(): HTMLElement {
    const form = el('form', { className: 'server-registration', attrs: { 'aria-label': 'Server registration' } });
    const adopt = gate(iconButton('Adopt existing', 'folder-open', 'register-adopt'), () => context.csrfToken !== null);
    const install = gate(iconButton('Install with SteamCMD', 'package', 'register-install'), () => context.csrfToken !== null);

    async function register(mode: ServerRegistrationMode): Promise<void> {
      const csrfToken = context.csrfToken;
      if (!csrfToken) {
        return;
      }

      showOutcome(output, 'Choose a folder...');
      const selection = await selectServerFolder(mode, csrfToken);
      showOutcome(output, mode === 'install' ? 'Installing server...' : 'Registering server...');
      const result: ServerRegistrationResponse = await registerServer({ installDir: selection.path, mode, activate: true }, csrfToken);
      const previousActiveId = activeServerId;
      const operation = result.operation;
      if (mode === 'install') {
        // The server runs the whole SteamCMD update before it answers, so an unsuccessful operation is a failed install
        // even though the request itself succeeded.
        const detail = operation?.message ? ` ${String(operation.message)}` : '';
        if (operation?.success === false) {
          showOutcome(output, `SteamCMD install failed.${detail}`, true);
        } else {
          showOutcome(output, operation ? `SteamCMD update finished.${detail}` : 'Server registered.');
        }
      } else {
        clearOutput();
      }

      showResponse(result.inventory);
      if (result.inventory.activeServerId !== previousActiveId) {
        announceServerChange(result.inventory);
      } else {
        context.refresh(root);
      }
    }

    form.addEventListener('submit', (event) => {
      event.preventDefault();
    });
    adopt.addEventListener('click', guardAction(async () => register('adopt')));
    install.addEventListener('click', guardAction(async () => register('install')));
    append(form, adopt, install);
    return form;
  }

  function buildCard(server: ServerCard): HTMLElement {
    const card = el('article', { className: `server-card${server.isActive ? ' server-card--active' : ''}` });
    const title = el('div', { className: 'server-card__title' });
    append(title, el('strong', { text: server.name }), el('span', { text: server.installDir || 'No install folder configured' }));

    const canWrite = (): boolean => context.csrfToken !== null;
    const remove = gate(
      iconOnlyButton('Remove from WRSM', 'trash-2', `${server.id}:remove`, 'icon-button--danger'),
      () => canWrite() && !isRunning(server.game)
    );

    const metrics = el('div', { className: 'server-card__metrics' });
    append(
      metrics,
      badge('Game', processText(server.game), stateTone(server.game)),
      badge('Windrose+', windrosePlusText(server), windrosePlusTone(server)),
      badge('RCON', server.rconConfigured ? 'Configured' : 'Missing', server.rconConfigured ? 'ok' : 'warn'),
      badge('Folder', server.installDirectoryExists ? 'Found' : 'Missing', server.installDirectoryExists ? 'ok' : 'warn')
    );

    const controls = el('div', { className: 'server-card__actions' });
    // Selecting the server answers only after its map is ready, which can take seconds, so a poll may have seen the
    // switch first and told the shell; then the answer has nothing left to announce.
    async function switchTo(csrfToken: string): Promise<void> {
      const inventory = await activateServer(server.id, csrfToken);
      clearOutput();
      context.setActiveServerName?.(activeServerOf(inventory)?.name ?? null);
      const alreadySeen = inventory.activeServerId === activeServerId;
      showResponse(inventory);
      if (!alreadySeen) {
        announceServerChange(inventory);
      }
    }

    const activate = gate(
      iconButton(server.isActive ? 'Selected' : 'Select', 'check-circle', `${server.id}:select`),
      () => canWrite() && !server.isActive
    );
    activate.setAttribute('aria-label', server.isActive ? 'Selected server' : 'Select server');
    const openFolder = gate(iconOnlyButton('Open folder', 'folder-open', `${server.id}:folder`), () => canWrite() && server.installDirectoryExists);
    const map = gate(iconOnlyButton('Live map', 'map', `${server.id}:map`), () => canWrite() || server.isActive);
    const quickActions = el('div', { className: 'server-card__quick-actions' });
    const autoStartLabel = el('label', { className: 'check-control' });
    const autoStart = el('input', { attrs: { 'data-focus-key': `${server.id}:autostart` } });
    autoStart.type = 'checkbox';
    autoStart.checked = server.autoStartOnAppLaunch;
    gate(autoStart, canWrite);
    append(autoStartLabel, autoStart, el('span', { text: 'Auto-start' }));

    activate.addEventListener('click', guardAction(async () => {
      const csrfToken = context.csrfToken;
      if (!csrfToken) {
        return;
      }

      await switchTo(csrfToken);
    }));

    openFolder.addEventListener('click', guardAction(async () => {
      const csrfToken = context.csrfToken;
      if (!csrfToken) {
        return;
      }

      clearOutput();
      await openServerFolder(server.id, csrfToken);
    }));

    autoStart.addEventListener('change', guardAction(async () => {
      const csrfToken = context.csrfToken;
      if (!csrfToken) {
        autoStart.checked = server.autoStartOnAppLaunch;
        return;
      }

      const next = autoStart.checked;
      showOutcome(output, next ? 'Enabling auto-start...' : 'Disabling auto-start...');
      await setServerAutoStart(server.id, next, csrfToken);
      showOutcome(output, next ? 'Auto-start enabled.' : 'Auto-start disabled.');
      context.refresh(root);
    }, () => {
      autoStart.checked = server.autoStartOnAppLaunch;
    }));

    remove.addEventListener('click', guardAction(async () => {
      const csrfToken = context.csrfToken;
      if (!csrfToken) {
        return;
      }

      const confirmed = await confirmAction({
        serverGuard: captureServerGuard(context),
        message: `Remove ${server.name} from WRSM? Server files will stay on disk.`,
        confirmLabel: 'Remove server',
        destructive: true,
        owner: root
      });
      if (!confirmed) {
        return;
      }

      showOutcome(output, 'Removing server...');
      const previousActiveId = activeServerId;
      const inventory = await removeServer(server.id, csrfToken);
      showOutcome(output, 'Server removed from WRSM.');
      context.setActiveServerName?.(activeServerOf(inventory)?.name ?? null);
      showResponse(inventory);
      if (server.isActive || inventory.activeServerId !== previousActiveId) {
        announceServerChange(inventory);
      } else {
        context.refresh(root);
      }
    }));

    map.addEventListener('click', guardAction(async () => {
      const csrfToken = context.csrfToken;
      if (csrfToken && !server.isActive) {
        await switchTo(csrfToken);
      }

      context.navigate?.('map');
    }));
    append(quickActions, openFolder, map, remove);
    append(controls, autoStartLabel, activate, quickActions);
    append(card, title, metrics, controls);
    return card;
  }

  function buildInventory(inventory: ServerInventory): void {
    gated.length = 0;
    const list = el('section', { className: 'server-card-list', attrs: { 'aria-label': 'Servers' } });
    if (inventory.servers.length === 0) {
      append(list, emptyState('No servers registered.'));
    } else {
      append(list, ...inventory.servers.map(buildCard));
    }

    content.replaceChildren(
      ...[
        readOnlyNotice(context.csrfToken, 'Write access is not available for this browser session.'),
        buildRegistration(),
        list
      ].filter((child): child is HTMLElement => child !== null)
    );
    root.dispatchEvent(new CustomEvent('wrsm:icons-needed', { bubbles: true }));
  }

  // `fromPoll` is false for an inventory a request of this view returned: that view announces its own changes.
  function showInventory(inventory: ServerInventory, fromPoll: boolean): void {
    context.setActiveServerName?.(activeServerOf(inventory)?.name ?? null);
    activeServerId = inventory.activeServerId;
    // Identical data needs no rebuild, which also keeps the keyboard focus where the admin left it.
    const signature = JSON.stringify(inventory);
    if (signature !== renderedSignature) {
      // Held back while a press is under way in the view or a confirmation is open, then applied right after.
      updateGate.run(() => {
        renderedSignature = signature;
        // The lock is applied before focus is handed back, so a control that must stay disabled is skipped.
        rebuildKeepingFocus(content, () => {
          buildInventory(inventory);
          applyControls();
        });
      });
    } else {
      // Also through the gate: data that is back to what is on screen replaces an update still being held back.
      updateGate.run(() => applyControls());
    }

    if (fromPoll) {
      context.observeActiveServer?.(inventory.activeServerId, { keep: root });
    }
  }

  async function refreshServers(): Promise<void> {
    const token = ++refreshToken;
    let inventory: ServerInventory;
    try {
      inventory = await getServers();
    } catch (error) {
      if (token !== refreshToken) {
        return;
      }

      if (renderedSignature === null) {
        content.replaceChildren(errorState(errorMessage(error, 'Servers unavailable')));
      } else {
        // The cards on screen are the last good read. Say so, and stop offering actions on them.
        notice.fail(error);
      }

      applyControls();
      return;
    }

    if (token !== refreshToken) {
      return;
    }

    notice.clear();
    showInventory(inventory, true);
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

      void refreshServers();
    }, SERVERS_REFRESH_MS);
  }

  root.addEventListener('wrsm:view-pause', stopTimer);
  root.addEventListener('wrsm:view-activate', startTimer);
  root.addEventListener('wrsm:view-resume', () => {
    startTimer();
    void refreshServers();
  });
  root.addEventListener('wrsm:view-refresh', () => {
    void refreshServers();
  });

  await refreshServers();
  startTimer();

  return root;
}

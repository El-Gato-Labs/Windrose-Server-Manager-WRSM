import {
  Archive,
  CheckCircle,
  CircleGauge,
  Copy,
  Download,
  Eye,
  EyeOff,
  FileCog,
  FileText,
  FolderOpen,
  Globe,
  LogOut,
  Map as MapIcon,
  Package,
  PanelLeftClose,
  PanelLeftOpen,
  Play,
  Power,
  RotateCcw,
  Sailboat,
  Server,
  Settings,
  Square,
  SquareTerminal,
  Trash2,
  Users
} from 'lucide';
import { ApiError, getHealth, getServers, getServerState, getSession, login, logout, type ServerInventory, type ServerState, type Session, type WrsmHealth } from './api';
import { append, el, errorState, hasUnsavedEdits, icon, inFlightGuard, type ViewContext, workspace } from './dom';
import { morphElement } from './patch';
import { classifyDependency } from './state';
import { renderConsoleView } from './views/console';
import { renderBackupsView } from './views/backups';
import { renderDashboardView } from './views/dashboard';
import { renderFilesView } from './views/files';
import { renderLogsView } from './views/logs';
import { renderMapView } from './views/map';
import { confirmAction, dismissConfirmDialog } from './confirmDialog';
import { renderModsView } from './views/mods';
import { renderPlayersView } from './views/players';
import { renderSettingsView } from './views/settings';
import { renderServersView } from './views/servers';
import { renderWorldView } from './views/world';

type NavItem = {
  id: ViewId;
  label: string;
  icon: string;
};

const SERVER_CHECK_MIN_INTERVAL_MS = 2000;
const HEALTH_POLL_MS = 15000;

type ViewId = 'servers' | 'dashboard' | 'players' | 'world' | 'map' | 'mods' | 'backups' | 'logs' | 'console' | 'settings' | 'files';

const navItems: NavItem[] = [
  { id: 'servers', label: 'Servers', icon: 'server' },
  { id: 'dashboard', label: 'Dashboard', icon: 'circle-gauge' },
  { id: 'map', label: 'Map', icon: 'map' },
  { id: 'players', label: 'Players', icon: 'users' },
  { id: 'console', label: 'Console', icon: 'square-terminal' },
  { id: 'world', label: 'World', icon: 'globe' },
  { id: 'mods', label: 'Mods', icon: 'package' },
  { id: 'backups', label: 'Backups', icon: 'archive' },
  { id: 'logs', label: 'Logs', icon: 'file-text' },
  { id: 'settings', label: 'Settings', icon: 'settings' },
  { id: 'files', label: 'Files', icon: 'file-cog' }
];

function isViewId(value: string): value is ViewId {
  return navItems.some((item) => item.id === value);
}

function safeText(value: string | undefined, fallback = 'Unknown'): string {
  return value && value.trim().length > 0 ? value : fallback;
}

function readCsrfToken(session: Session): string | null {
  return session.csrfToken.trim().length > 0 ? session.csrfToken : null;
}

// A view with a request in flight is the only place its result can be shown, so it is never discarded.
function isViewBusy(view: HTMLElement): boolean {
  return view.dataset.busy === 'true' || view.querySelector('[data-in-flight]') !== null;
}

function activeServerName(inventory: ServerInventory): string | null {
  const active = inventory.servers.find((server) => server.id === inventory.activeServerId || server.isActive);
  return active?.name ?? null;
}

function readSidebarCollapsedPreference(): boolean {
  try {
    const storage = window.localStorage;
    return typeof storage?.getItem === 'function' && storage.getItem('wrsm-sidebar-collapsed') === 'true';
  } catch {
    return false;
  }
}

function writeSidebarCollapsedPreference(collapsed: boolean): void {
  try {
    const storage = window.localStorage;
    if (typeof storage?.setItem === 'function') {
      storage.setItem('wrsm-sidebar-collapsed', String(collapsed));
    }
  } catch {
    // Sidebar state is a convenience preference; blocked storage should not break navigation.
  }
}

type Nav = {
  element: HTMLElement;
  // Moves the active mark and the server name in place, so the button that has keyboard focus is never replaced.
  update: (activeView: ViewId, selectedServerName: string | null) => void;
};

function createNav(onNavigate: (view: ViewId) => void): Nav {
  const nav = el('nav', { className: 'nav-list' });
  const buttons = new Map<ViewId, HTMLButtonElement>();
  const scopeName = el('span');

  for (const [index, item] of navItems.entries()) {
    const button = el('button', { className: 'nav-item' });
    button.type = 'button';
    button.addEventListener('click', () => onNavigate(item.id));
    append(button, icon(item.icon), el('span', { text: item.label }));
    buttons.set(item.id, button);
    nav.append(button);
    if (index === 0) {
      nav.append(el('div', { className: 'nav-server-scope' }, scopeName));
    }
  }

  return {
    element: nav,
    update: (activeView, selectedServerName) => {
      for (const [id, button] of buttons) {
        const active = id === activeView;
        button.classList.toggle('nav-item--active', active);
        button.setAttribute('aria-current', active ? 'page' : 'false');
      }

      const name = selectedServerName ?? 'No server selected';
      if (scopeName.textContent !== name) {
        scopeName.textContent = name;
      }
    }
  };
}

// What the shell last learned about WRSM itself: the last health it read, and whether the latest read got through.
type HealthReading = {
  health: WrsmHealth | null;
  reachable: boolean;
};

const UNREACHABLE_DEPENDENCY = { status: 'unreachable', version: '' };

function dependencyOf(reading: HealthReading): NonNullable<WrsmHealth['windrosePlus']> {
  return reading.reachable ? reading.health?.windrosePlus ?? UNREACHABLE_DEPENDENCY : UNREACHABLE_DEPENDENCY;
}

type PillTone = 'ok' | 'warn' | 'neutral' | 'danger';

// What the shell last learned about the game: undefined until it was read, null when it could not be.
type GameReading = ServerState | null | undefined;

function gamePill(reading: HealthReading, game: GameReading): { text: string; tone: PillTone } {
  if (!reading.reachable) {
    return { text: 'WRSM unreachable', tone: 'danger' };
  }

  if (!game) {
    return game === null ? { text: 'State unknown', tone: 'warn' } : { text: 'Checking', tone: 'neutral' };
  }

  const state = String(game.game.state).toLowerCase();
  if (state === 'running') {
    if (game.notRespondingSince) {
      return { text: 'Not responding', tone: 'danger' };
    }

    const dependency = dependencyOf(reading);
    return classifyDependency(dependency) === 'healthy'
      ? { text: 'Running', tone: 'ok' }
      : { text: `Running, WindrosePlus ${safeText(dependency.status, 'unknown').toLowerCase()}`, tone: 'warn' };
  }

  const text = safeText(state.charAt(0).toUpperCase() + state.slice(1));
  return { text, tone: state === 'stopped' ? 'neutral' : state === 'failed' ? 'danger' : 'warn' };
}

function buildStatusPill(reading: HealthReading, game: GameReading): HTMLElement {
  const { text, tone } = gamePill(reading, game);
  const pill = el('div', { className: `status-pill status-pill--${tone}`, attrs: { role: 'group', 'aria-label': `Game server: ${text}` } });
  append(pill, el('span', { className: 'status-dot', attrs: { 'aria-hidden': 'true' } }), el('span', { text }));
  return pill;
}

// What the dashboard has to say about WRSM and WindrosePlus: nothing while both do their work. WindrosePlus runs inside
// the game, so it has nothing to report while the game is down, starting or stopping.
function dependencyMessage(reading: HealthReading, game: GameReading): string {
  if (!reading.reachable) {
    return '';
  }

  // Not said before the state of the game was read either: it may turn out to be stopped.
  const quiet = game === undefined || (game !== null && String(game.game.state).toLowerCase() !== 'running');
  const dependency = dependencyOf(reading);
  if (quiet || classifyDependency(dependency) === 'healthy') {
    return '';
  }

  const reason = dependency.reason?.trim();
  return `WindrosePlus is ${safeText(dependency.status, 'unknown').toLowerCase()}.${reason ? ` ${reason}` : ''}`;
}

function versionSummary(health: WrsmHealth | null): string {
  return `WRSM ${safeText(health?.version)}, WindrosePlus ${safeText(health?.windrosePlus?.version)}`;
}

function loadingWorkspace(title: string): HTMLElement {
  const root = workspace(title);
  append(root, el('p', { className: 'state state--empty', text: 'Loading data...' }));
  return root;
}

function viewTitle(view: ViewId): string {
  return {
    servers: 'Servers',
    dashboard: 'Dashboard',
    players: 'Players',
    world: 'World',
    map: 'Map',
    mods: 'Mods',
    backups: 'Backups',
    logs: 'Logs',
    console: 'Console',
    settings: 'Settings',
    files: 'Files'
  }[view];
}

async function renderView(view: ViewId, context: ViewContext): Promise<HTMLElement> {
  switch (view) {
    case 'servers':
      return await renderServersView(context);
    case 'dashboard':
      return await renderDashboardView(context);
    case 'players':
      return await renderPlayersView(context);
    case 'world':
      return await renderWorldView(context);
    case 'map':
      return await renderMapView(context);
    case 'mods':
      return await renderModsView(context);
    case 'backups':
      return await renderBackupsView(context);
    case 'logs':
      return await renderLogsView();
    case 'console':
      return await renderConsoleView(context);
    case 'settings':
      return await renderSettingsView(context);
    case 'files':
      return await renderFilesView(context);
  }
}

function renderShell(
  root: HTMLElement,
  initialHealth: WrsmHealth | null,
  csrfToken: string | null,
  authEnabled: boolean,
  errors: { health?: string; session?: string }
): void {
  let reading: HealthReading = { health: initialHealth, reachable: initialHealth !== null };
  let gameReading: GameReading;
  // Counts what was learned about the game, so a read that began before the last of it does not replace it.
  let gameReadings = 0;
  let lastHealthAt = Date.now();
  let healthInFlight = false;
  let healthTimer: number | null = null;
  let activeView: ViewId = 'dashboard';
  let selectedServerName: string | null = null;
  let pendingFocusId: string | null = null;
  let renderToken = 0;
  let sidebarCollapsed = readSidebarCollapsedPreference();
  let menuOpen = false;
  // The active server the app last saw in an inventory; undefined until the first one arrives.
  let knownActiveServerId: string | null | undefined;
  let lastServerCheckAt = 0;
  // Bumped by every announced change. An inventory read that started before it describes a state that is already past.
  let serverEpoch = 0;

  const shell = el('div', { className: 'app-shell' });
  const sidebar = el('aside', { className: 'sidebar', attrs: { 'aria-label': 'Primary' } });

  const brand = el('div', { className: 'brand' });
  const brandMark = el('span', { className: 'brand-mark', attrs: { 'aria-hidden': 'true' } });
  const brandCopy = el('div');
  append(
    brandCopy,
    el('span', { className: 'brand-text', text: 'WRSM' })
  );
  append(brandMark, icon('sailboat'));
  append(brand, brandMark, brandCopy);
  const sidebarToggle = el('button', { className: 'sidebar-toggle', attrs: { type: 'button' } });
  sidebarToggle.addEventListener('click', () => {
    setSidebarCollapsed(!sidebarCollapsed);
  });
  // On a narrow screen the navigation folds away behind this button; the stylesheet shows one of the two toggles.
  const menuToggle = el('button', {
    className: 'button menu-toggle',
    text: 'Menu',
    attrs: { type: 'button', 'aria-expanded': 'false', 'aria-controls': 'primary-navigation' }
  });
  menuToggle.addEventListener('click', () => setMenuOpen(!menuOpen));
  sidebar.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && menuOpen) {
      setMenuOpen(false);
      menuToggle.focus();
    }
  });
  append(brand, sidebarToggle, menuToggle);

  const main = el('main', { className: 'main-panel' });

  // The pill, the notice and the version line are patched in place whenever the state behind them is read again.
  const statusPill = buildStatusPill(reading, gameReading);
  const chromeSlot = el('div', { className: 'chrome-slot' });
  const dependencyNotice = el('p', { className: 'state dependency-notice', attrs: { role: 'status' } });
  const versionLine = el('p', { className: 'version-line', text: versionSummary(reading.health) });
  // Present only while WRSM's health cannot be read, so the page holds no empty alert the rest of the time.
  let healthNotice: HTMLElement | null = null;

  const nav = createNav((view) => {
    activeView = view;
    // The button that was pressed folds away with the menu; focus goes to what opened it instead of nowhere.
    if (menuOpen) {
      setMenuOpen(false);
      menuToggle.focus();
    }
    void renderActiveView();
  });
  nav.element.id = 'primary-navigation';
  nav.update(activeView, selectedServerName);
  const workspaceSlot = el('div', { className: 'workspace-slot' });
  const viewCache = new Map<ViewId, HTMLElement>();
  // Bumped whenever the cache is discarded so a view still rendering for the previous server is never cached.
  let cacheGeneration = 0;
  workspaceSlot.addEventListener('wrsm:icons-needed', () => renderIcons());

  const context: ViewContext = {
    csrfToken,
    refresh: (view) => {
      if (view) {
        // A view that was discarded (another server was selected) has nothing left to refresh.
        if (!workspaceSlot.contains(view) && !Array.from(viewCache.values()).includes(view)) {
          return;
        }

        // The view asked for this itself, so it may rebuild even what the admin has edited and saved.
        view.dispatchEvent(new CustomEvent('wrsm:view-refresh', { detail: { caused: true } }));
        renderIcons();
        return;
      }

      const cachedView = viewCache.get(activeView);
      if (cachedView && workspaceSlot.contains(cachedView)) {
        cachedView.dispatchEvent(new CustomEvent('wrsm:view-refresh'));
        renderIcons();
        return;
      }

      void renderActiveView();
    },
    navigate: (view, focusId) => {
      if (!isViewId(view)) {
        return;
      }

      activeView = view;
      pendingFocusId = focusId ?? null;
      void renderActiveView();
    },
    setActiveServerName: (name) => {
      if (name === selectedServerName) {
        return;
      }

      selectedServerName = name;
      nav.update(activeView, selectedServerName);
    },
    observeActiveServer: (activeServerId, options) => {
      // A view that was discarded in the meantime is no witness: what it read may predate the change it was discarded for.
      const reporter = options?.keep;
      if (reporter && !reporter.isConnected && !Array.from(viewCache.values()).includes(reporter)) {
        return;
      }

      if (knownActiveServerId === undefined || activeServerId === knownActiveServerId) {
        knownActiveServerId = activeServerId;
        return;
      }

      // Another tab, or the server itself (an install that activates its new server), switched the selection.
      context.serverChanged?.({ ...(options?.keep ? { keep: options.keep } : {}), activeServerId });
    },
    serverEpoch: () => serverEpoch,
    activeServerId: () => knownActiveServerId,
    reportServerState: (state, epoch) => {
      if (epoch !== serverEpoch) {
        return;
      }

      gameReading = state;
      gameReadings += 1;
      paintHealth();
    },
    serverChanged: (options) => {
      cacheGeneration += 1;
      serverEpoch += 1;
      // The state on show is the previous server's.
      gameReading = undefined;
      paintHealth();
      void pollGame();
      // A question about the previous server must not be answered for the new one.
      dismissConfirmDialog();
      if (options?.activeServerId !== undefined) {
        knownActiveServerId = options.activeServerId;
      }

      // The caller's own view stays (wherever it is) so the result of what it just did is not thrown away with the
      // rest, and so does any view with a request in flight, which would otherwise finish into a view nobody sees.
      const retained = new Map<ViewId, HTMLElement>();
      for (const [id, cachedView] of viewCache) {
        if (cachedView === options?.keep || isViewBusy(cachedView)) {
          retained.set(id, cachedView);
        }
      }

      const displayed = retained.get(activeView);
      const displayedStays = displayed !== undefined && workspaceSlot.contains(displayed);
      for (const cachedView of viewCache.values()) {
        if (!Array.from(retained.values()).includes(cachedView)) {
          cachedView.dispatchEvent(new CustomEvent('wrsm:view-pause'));
        }
      }
      viewCache.clear();
      for (const [id, retainedView] of retained) {
        viewCache.set(id, retainedView);
      }
      void refreshSelectedServerName(false, true);

      for (const retainedView of retained.values()) {
        // Edits made for the previous server must not stay on screen: saving them would write them into the new one.
        retainedView.dispatchEvent(new CustomEvent('wrsm:view-refresh', { detail: { caused: true } }));
      }

      if (displayedStays) {
        renderIcons();
      } else {
        void renderActiveView();
      }

      scheduleViewCacheWarmup();
    }
  };

  function setSidebarCollapsed(collapsed: boolean): void {
    sidebarCollapsed = collapsed;
    writeSidebarCollapsedPreference(collapsed);
    shell.classList.toggle('app-shell--sidebar-collapsed', collapsed);
    sidebarToggle.setAttribute('aria-label', collapsed ? 'Expand sidebar' : 'Collapse sidebar');
    sidebarToggle.setAttribute('title', collapsed ? 'Expand sidebar' : 'Collapse sidebar');
    sidebarToggle.replaceChildren(icon(collapsed ? 'panel-left-open' : 'panel-left-close'));
    renderIcons();
  }

  function setMenuOpen(open: boolean): void {
    menuOpen = open;
    shell.classList.toggle('app-shell--menu-open', open);
    menuToggle.setAttribute('aria-expanded', String(open));
  }

  async function renderActiveView(options: { force?: boolean } = {}): Promise<void> {
    const currentToken = ++renderToken;
    nav.update(activeView, selectedServerName);
    chromeSlot.replaceChildren();
    versionLine.hidden = activeView !== 'dashboard';
    if (activeView === 'dashboard') {
      // The dashboard leads with the server's own name and state.
      append(chromeSlot, dependencyNotice);
    } else {
      append(chromeSlot, el('header', { className: 'view-bar' }, el('h1', { text: viewTitle(activeView) }), statusPill));
    }
    const cachedView = viewCache.get(activeView);
    if (cachedView && !options.force) {
      replaceWorkspace(cachedView);
      cachedView.dispatchEvent(new CustomEvent('wrsm:view-resume'));
      renderIcons();
      focusPendingSettingsTarget(workspaceSlot);
      // A cached view may predate a server switch made elsewhere; this is the moment to find out.
      checkSelectedServer();
      return;
    }

    if (!cachedView) {
      replaceWorkspace(loadingWorkspace(viewTitle(activeView)));
    }

    try {
      const view = await renderView(activeView, context);
      if (currentToken === renderToken) {
        viewCache.set(activeView, view);
        replaceWorkspace(view);
        view.dispatchEvent(new CustomEvent('wrsm:view-activate'));
        renderIcons();
        focusPendingSettingsTarget(workspaceSlot);
      }
    } catch (viewError) {
      if (currentToken === renderToken) {
        const fallback = workspace(viewTitle(activeView));
        append(fallback, errorState(viewError instanceof Error ? viewError.message : 'View unavailable'));
        replaceWorkspace(fallback);
      }
    }
  }

  function replaceWorkspace(...nodes: Node[]): void {
    for (const child of Array.from(workspaceSlot.children)) {
      child.dispatchEvent(new CustomEvent('wrsm:view-pause'));
    }
    workspaceSlot.replaceChildren(...nodes);
  }

  append(sidebar, brand, nav.element);
  if (authEnabled && csrfToken) {
    const signOut = el('button', { className: 'nav-item nav-sign-out', attrs: { type: 'button' } });
    append(signOut, icon('log-out'), el('span', { text: 'Sign out' }));
    signOut.addEventListener('click', inFlightGuard([signOut], async () => {
      if (hasUnsavedView() && !await confirmAction({
        message: 'Sign out? Unsaved changes will be lost.',
        confirmLabel: 'Sign out',
        destructive: true,
        owner: shell
      })) {
        return;
      }

      try {
        await logout(csrfToken);
      } catch (error) {
        // The session has already ended: there is nothing left to sign out of.
        if (!isUnauthorized(error)) {
          throw error;
        }
      }

      closeShell();
      await renderApp(root);
    }, (error) => showHealthError(failureMessage(error, 'Sign out failed'))));
    append(sidebar, signOut);
  }
  append(main, chromeSlot);
  if (errors.health) {
    showHealthError(errors.health);
  }

  if (errors.session) {
    append(main, errorState(errors.session));
  }

  append(main, workspaceSlot, versionLine);
  append(shell, sidebar, main);
  root.replaceChildren(shell);
  setSidebarCollapsed(sidebarCollapsed);
  void renderActiveView();
  void pollGame();
  if (csrfToken) {
    lastServerCheckAt = Date.now();
    void refreshSelectedServerName();
    scheduleViewCacheWarmup();
  }

  document.addEventListener('visibilitychange', onReturnToApp);
  window.addEventListener('focus', onReturnToApp);
  window.addEventListener('beforeunload', onBeforeUnload);
  healthTimer = window.setInterval(() => {
    if (document.visibilityState !== 'hidden') {
      void pollHealth();
    }
  }, HEALTH_POLL_MS);

  function paintHealth(): void {
    morphElement(statusPill, buildStatusPill(reading, gameReading));
    const notice = dependencyMessage(reading, gameReading);
    if (dependencyNotice.textContent !== notice) {
      dependencyNotice.textContent = notice;
    }
    const summary = versionSummary(reading.health);
    if (versionLine.textContent !== summary) {
      versionLine.textContent = summary;
    }
  }

  function showHealthError(message: string | null): void {
    if (message === null) {
      healthNotice?.remove();
      healthNotice = null;
      return;
    }

    if (!healthNotice) {
      healthNotice = errorState(message);
      chromeSlot.after(healthNotice);
      return;
    }

    // Written only when it changes: a poll that fails the same way every time must not announce itself again.
    if (healthNotice.textContent !== message) {
      healthNotice.textContent = message;
    }
  }

  // The state of the game, for the pill. A read that a switch to another server overtook describes the wrong one, and
  // one that a newer reading overtook is old.
  async function pollGame(): Promise<void> {
    const epoch = serverEpoch;
    const readingsBefore = gameReadings;
    const state = await getServerState().catch(() => null);
    if (epoch === serverEpoch && readingsBefore === gameReadings && shell.isConnected) {
      gameReading = state;
      gameReadings += 1;
      paintHealth();
    }
  }

  // The health the shell shows is read again on a timer, so a WRSM that went down (or came back) is not shown as it was.
  async function pollHealth(): Promise<void> {
    if (!shell.isConnected) {
      stopListening();
      return;
    }

    if (healthInFlight) {
      return;
    }

    healthInFlight = true;
    void pollGame();
    try {
      const health = await getHealth();
      reading = { health, reachable: true };
      showHealthError(null);
    } catch (healthError) {
      reading = { health: reading.health, reachable: false };
      showHealthError(healthError instanceof Error ? healthError.message : 'WRSM health failed');
    } finally {
      healthInFlight = false;
    }

    lastHealthAt = Date.now();
    if (shell.isConnected) {
      paintHealth();
    }
  }

  // Everything the shell registered outside itself goes when the shell does.
  function stopListening(): void {
    if (healthTimer !== null) {
      window.clearInterval(healthTimer);
      healthTimer = null;
    }

    document.removeEventListener('visibilitychange', onReturnToApp);
    window.removeEventListener('focus', onReturnToApp);
    window.removeEventListener('beforeunload', onBeforeUnload);
  }

  // The views poll and stream on their own until they are told to stop.
  function closeShell(): void {
    stopListening();
    cacheGeneration += 1;
    for (const view of openViews()) {
      view.dispatchEvent(new CustomEvent('wrsm:view-pause'));
    }
    viewCache.clear();
  }

  function openViews(): HTMLElement[] {
    return [...viewCache.values(), ...Array.from(workspaceSlot.children).filter((child): child is HTMLElement => child instanceof HTMLElement)];
  }

  function hasUnsavedView(): boolean {
    return openViews().some(hasUnsavedEdits);
  }

  // Leaving the page with an editor that holds unsaved edits asks first.
  function onBeforeUnload(event: BeforeUnloadEvent): void {
    if (!shell.isConnected) {
      stopListening();
      return;
    }

    if (hasUnsavedView()) {
      event.preventDefault();
      event.returnValue = '';
    }
  }

  function scheduleViewCacheWarmup(): void {
    window.setTimeout(() => {
      void warmViewCache();
    }, 250);
  }

  // Reads the inventory for the sidebar name and for the active server id. `announce` is false when the caller has
  // just announced a change itself, so the id read here becomes the baseline instead of a second change. A `background`
  // read that fails leaves the name alone: one dropped request must not blank a name that is still right.
  async function refreshSelectedServerName(announce = true, background = false): Promise<void> {
    const epoch = serverEpoch;
    try {
      const inventory = await getServers();
      if (epoch !== serverEpoch) {
        return;
      }

      context.setActiveServerName?.(activeServerName(inventory));
      if (announce) {
        context.observeActiveServer?.(inventory.activeServerId);
      } else {
        knownActiveServerId = inventory.activeServerId;
      }
    } catch {
      if (!background && epoch === serverEpoch) {
        context.setActiveServerName?.(null);
      }
    }
  }

  // At most one inventory read per couple of seconds, whichever of navigation, focus and visibility asks.
  function checkSelectedServer(): void {
    const now = Date.now();
    if (!csrfToken || !shell.isConnected || now - lastServerCheckAt < SERVER_CHECK_MIN_INTERVAL_MS) {
      return;
    }

    lastServerCheckAt = now;
    void refreshSelectedServerName(true, true);
  }

  function onReturnToApp(): void {
    if (!shell.isConnected) {
      stopListening();
      return;
    }

    if (document.visibilityState !== 'hidden') {
      checkSelectedServer();
      // A timer that was held back while the page was hidden has not run; do not wait out the rest of its period.
      if (Date.now() - lastHealthAt >= HEALTH_POLL_MS) {
        void pollHealth();
      }
    }
  }

  function focusPendingSettingsTarget(slot: HTMLElement): void {
    if (!pendingFocusId) {
      return;
    }

    const target = slot.querySelector<HTMLElement>(`#${pendingFocusId}`);
    pendingFocusId = null;
    if (!target) {
      return;
    }

    target.scrollIntoView?.({ block: 'start' });
    const control = target.querySelector<HTMLElement>('input, button, select, textarea');
    (control ?? target).focus();
  }

  async function warmViewCache(): Promise<void> {
    if (!shell.isConnected || typeof document === 'undefined') {
      return;
    }

    const generation = cacheGeneration;
    for (const item of navItems) {
      if (!shell.isConnected || typeof document === 'undefined' || generation !== cacheGeneration) {
        return;
      }

      if (item.id === activeView || viewCache.has(item.id)) {
        continue;
      }

      try {
        const view = await renderView(item.id, context);
        if (generation !== cacheGeneration) {
          return;
        }

        if (!viewCache.has(item.id)) {
          viewCache.set(item.id, view);
        }
      } catch (viewError) {
        if (generation !== cacheGeneration) {
          return;
        }

        const fallback = workspace(viewTitle(item.id));
        append(fallback, errorState(viewError instanceof Error ? viewError.message : 'View unavailable'));
        viewCache.set(item.id, fallback);
      }

      await new Promise((resolve) => window.setTimeout(resolve, 50));
    }
  }
}

function renderIcons(): void {
  window.requestAnimationFrame(() => {
    const icons = {
      Archive,
      CheckCircle,
      CircleGauge,
      Copy,
      Download,
      Eye,
      EyeOff,
      FileCog,
      FileText,
      FolderOpen,
      Globe,
      LogOut,
      Map: MapIcon,
      Package,
      PanelLeftClose,
      PanelLeftOpen,
      Play,
      Power,
      RotateCcw,
      Sailboat,
      Server,
      Settings,
      Square,
      SquareTerminal,
      Trash2,
      Users
    };

    import('lucide').then(({ createIcons }) => {
      createIcons({ icons });
    });
  });
}

function isUnauthorized(reason: unknown): boolean {
  return reason instanceof ApiError && reason.status === 401;
}

function failureMessage(reason: unknown, fallback: string): string {
  return reason instanceof Error ? reason.message : fallback;
}

// With authentication on, the session endpoint answers 401 until the admin has signed in.
function renderLogin(root: HTMLElement): void {
  const page = el('main', { className: 'login-shell' });
  const form = el('form', { className: 'login-form' });
  const password = el('input', {
    attrs: { type: 'password', name: 'password', autocomplete: 'current-password', required: true }
  });
  const field = el('label', { className: 'settings-field' }, el('span', { text: 'Password' }), password);
  const submit = el('button', { className: 'button button--primary', text: 'Sign in', attrs: { type: 'submit' } });
  const failure = errorState('');
  failure.hidden = true;

  let failed = false;
  const signIn = inFlightGuard([password, submit], async () => {
    failed = false;
    failure.hidden = true;
    await login(password.value);
    await renderApp(root);
  }, (error) => {
    failed = true;
    failure.textContent = failureMessage(error, 'Sign in failed');
    failure.hidden = false;
  }, () => {
    password.disabled = false;
    submit.disabled = false;
    if (failed) {
      password.focus();
    }
  });

  form.addEventListener('submit', (event) => {
    event.preventDefault();
    signIn();
  });
  append(form, el('h1', { text: 'WRSM' }), field, failure, submit);
  append(page, form);
  root.replaceChildren(page);
}

export async function renderApp(root: HTMLElement): Promise<void> {
  root.replaceChildren(el('div', { className: 'loading-shell', text: 'Loading WRSM...' }));

  const [healthResult, sessionResult] = await Promise.allSettled([getHealth(), getSession()]);
  if (sessionResult.status === 'rejected' && isUnauthorized(sessionResult.reason)) {
    renderLogin(root);
    return;
  }

  const health = healthResult.status === 'fulfilled' ? healthResult.value : null;
  const session = sessionResult.status === 'fulfilled' ? sessionResult.value : null;
  const csrfToken = session ? readCsrfToken(session) : null;
  const errors = {
    ...(healthResult.status === 'rejected' ? { health: failureMessage(healthResult.reason, 'WRSM health failed') } : {}),
    ...(sessionResult.status === 'rejected' ? { session: failureMessage(sessionResult.reason, 'WRSM session failed') } : {})
  };

  renderShell(root, health, csrfToken, session?.authEnabled === true, errors);
  renderIcons();
}

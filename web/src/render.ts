import {
  Activity,
  Archive,
  ChartNoAxesColumnIncreasing,
  CheckCircle,
  CircleGauge,
  Eye,
  EyeOff,
  FileText,
  FolderOpen,
  Map as MapIcon,
  Package,
  PanelLeftClose,
  PanelLeftOpen,
  Power,
  Sailboat,
  Server,
  Settings,
  SquareTerminal,
  Trash2,
  Users
} from 'lucide';
import { getHealth, getServers, getSession, type ServerInventory, type Session, type WrsmHealth } from './api';
import { append, el, errorState, icon, type ViewContext, workspace } from './dom';
import { classifyDependency } from './state';
import { renderConsoleView } from './views/console';
import { renderBackupsView } from './views/backups';
import { renderDashboardView } from './views/dashboard';
import { renderFilesView } from './views/files';
import { renderLogsView } from './views/logs';
import { renderMapView } from './views/map';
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

type ViewId = 'servers' | 'dashboard' | 'players' | 'world' | 'map' | 'mods' | 'backups' | 'logs' | 'console' | 'settings' | 'files';

const navItems: NavItem[] = [
  { id: 'servers', label: 'Servers', icon: 'server' },
  { id: 'dashboard', label: 'Dashboard', icon: 'circle-gauge' },
  { id: 'map', label: 'Map', icon: 'map' },
  { id: 'players', label: 'Players', icon: 'users' },
  { id: 'console', label: 'Console', icon: 'square-terminal' },
  { id: 'world', label: 'World', icon: 'server' },
  { id: 'mods', label: 'Mods', icon: 'package' },
  { id: 'backups', label: 'Backups', icon: 'archive' },
  { id: 'logs', label: 'Logs', icon: 'file-text' },
  { id: 'settings', label: 'Settings', icon: 'settings' },
  { id: 'files', label: 'Files', icon: 'file-text' }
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

function createNav(activeView: ViewId, selectedServerName: string | null, onNavigate: (view: ViewId) => void): HTMLElement {
  const nav = el('nav', { className: 'nav-list' });

  for (const [index, item] of navItems.entries()) {
    const active = item.id === activeView;
    const button = el('button', { className: `nav-item${active ? ' nav-item--active' : ''}` });
    button.type = 'button';
    button.setAttribute('aria-current', active ? 'page' : 'false');
    button.addEventListener('click', () => onNavigate(item.id));
    append(button, icon(item.icon), el('span', { text: item.label }));
    nav.append(button);
    if (index === 0) {
      const scope = el('div', { className: 'nav-server-scope' });
      append(scope, el('span', { text: selectedServerName ?? 'No server selected' }));
      nav.append(scope);
    }
  }

  return nav;
}

function healthClass(value: string | undefined): string {
  const normalized = safeText(value).toLowerCase();
  if (['ok', 'healthy', 'running', 'enabled'].includes(normalized)) {
    return 'health-value--ok';
  }
  if (['unknown', 'degraded', 'unreachable'].includes(normalized)) {
    return 'health-value--warn';
  }
  return 'health-value--neutral';
}

function createStatusCard(iconName: string, label: string, value: string, meta: string, tone = 'neutral'): HTMLElement {
  const card = el('article', { className: `status-card status-card--${tone}` });
  const heading = el('div', { className: 'card-heading' });
  append(heading, icon(iconName), el('span', { text: label }));

  append(card, heading, el('strong', { className: healthClass(value), text: value }), el('span', { className: 'meta', text: meta }));
  return card;
}

function loadingWorkspace(title: string): HTMLElement {
  const root = workspace(title);
  append(root, el('p', { className: 'state state--empty', text: 'Loading data...' }));
  return root;
}

function viewTitle(view: ViewId): string {
  return {
    servers: 'Servers',
    dashboard: 'Server overview',
    players: 'Player tools',
    world: 'World controls',
    map: 'Map view',
    mods: 'Mods',
    backups: 'Backups',
    logs: 'Admin log',
    console: 'Console',
    settings: 'Settings',
    files: 'Config files'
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
  health: WrsmHealth | null,
  csrfToken: string | null,
  error?: string
): void {
  const dependency = health?.windrosePlus ?? { status: 'unreachable', version: '' };
  const dependencyState = classifyDependency(dependency);
  const statusText = dependencyState === 'healthy' ? 'Healthy' : 'Degraded';
  const statusClass = dependencyState === 'healthy' ? 'status-pill--healthy' : 'status-pill--degraded';
  let activeView: ViewId = 'dashboard';
  let selectedServerName: string | null = null;
  let pendingFocusId: string | null = null;
  let renderToken = 0;
  let sidebarCollapsed = readSidebarCollapsedPreference();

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
  append(brand, sidebarToggle);

  const main = el('main', { className: 'main-panel' });

  const statusPill = el('div', {
    className: `status-pill ${statusClass}`,
    attrs: { 'aria-label': `WindrosePlus status ${statusText}` }
  });
  append(statusPill, el('span', { className: 'status-dot', attrs: { 'aria-hidden': 'true' } }), el('span', { text: statusText }));

  const chromeSlot = el('div', { className: 'chrome-slot' });

  const statusGrid = el('section', { className: 'status-grid', attrs: { 'aria-label': 'System status' } });
  append(
    statusGrid,
    createStatusCard('activity', 'WRSM', safeText(health?.status), 'Service state', dependencyState),
    createStatusCard('chart-no-axes-column-increasing', 'WRSM version', safeText(health?.version), 'Installed build', 'neutral'),
    createStatusCard('server', 'WindrosePlus', safeText(dependency.version), dependencyState === 'healthy' ? 'Current installed' : safeText(dependency.status), dependencyState)
  );

  let nav = createNav(activeView, selectedServerName, (view) => {
    activeView = view;
    void renderActiveView();
  });
  const workspaceSlot = el('div', { className: 'workspace-slot' });
  const viewCache = new Map<ViewId, HTMLElement>();
  workspaceSlot.addEventListener('wrsm:icons-needed', () => renderIcons());

  const context: ViewContext = {
    csrfToken,
    refresh: () => {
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
      replaceNav();
    }
  };

  function replaceNav(): void {
    const nextNav = createNav(activeView, selectedServerName, (view) => {
      activeView = view;
      void renderActiveView();
    });
    nav.replaceWith(nextNav);
    nav = nextNav;
    renderIcons();
  }

  function setSidebarCollapsed(collapsed: boolean): void {
    sidebarCollapsed = collapsed;
    writeSidebarCollapsedPreference(collapsed);
    shell.classList.toggle('app-shell--sidebar-collapsed', collapsed);
    sidebarToggle.setAttribute('aria-label', collapsed ? 'Expand sidebar' : 'Collapse sidebar');
    sidebarToggle.setAttribute('title', collapsed ? 'Expand sidebar' : 'Collapse sidebar');
    sidebarToggle.replaceChildren(icon(collapsed ? 'panel-left-open' : 'panel-left-close'));
    renderIcons();
  }

  async function renderActiveView(options: { force?: boolean } = {}): Promise<void> {
    const currentToken = ++renderToken;
    replaceNav();
    chromeSlot.replaceChildren();
    if (activeView === 'dashboard') {
      const topBar = el('header', { className: 'top-bar' });
      const titleGroup = el('div');
      append(titleGroup, el('h1', { text: 'Windrose Server Manager' }));
      append(topBar, titleGroup, statusPill.cloneNode(true));
      append(chromeSlot, topBar, statusGrid.cloneNode(true));
    } else {
      const viewBar = el('header', { className: 'view-bar' });
      append(viewBar, el('h1', { text: viewTitle(activeView) }), statusPill.cloneNode(true));
      append(chromeSlot, viewBar);
    }
    const cachedView = viewCache.get(activeView);
    if (cachedView && !options.force) {
      replaceWorkspace(cachedView);
      cachedView.dispatchEvent(new CustomEvent('wrsm:view-resume'));
      renderIcons();
      focusPendingSettingsTarget(workspaceSlot);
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

  append(sidebar, brand, nav);
  append(main, chromeSlot);
  if (error) {
    append(main, errorState(error));
  }

  append(main, workspaceSlot);
  append(shell, sidebar, main);
  root.replaceChildren(shell);
  setSidebarCollapsed(sidebarCollapsed);
  void renderActiveView();
  if (csrfToken) {
    void refreshSelectedServerName();
    window.setTimeout(() => {
      void warmViewCache();
    }, 250);
  }

  async function refreshSelectedServerName(): Promise<void> {
    try {
      const inventory = await getServers();
      context.setActiveServerName?.(activeServerName(inventory));
    } catch {
      context.setActiveServerName?.(null);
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

    for (const item of navItems) {
      if (!shell.isConnected || typeof document === 'undefined') {
        return;
      }

      if (item.id === activeView || viewCache.has(item.id)) {
        continue;
      }

      try {
        const view = await renderView(item.id, context);
        if (!viewCache.has(item.id)) {
          viewCache.set(item.id, view);
        }
      } catch (viewError) {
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
      Activity,
      Archive,
      ChartNoAxesColumnIncreasing,
      CheckCircle,
      CircleGauge,
      Eye,
      EyeOff,
      FileText,
      FolderOpen,
      Map: MapIcon,
      Package,
      PanelLeftClose,
      PanelLeftOpen,
      Power,
      Sailboat,
      Server,
      Settings,
      SquareTerminal,
      Trash2,
      Users
    };

    import('lucide').then(({ createIcons }) => {
      createIcons({ icons });
    });
  });
}

export async function renderApp(root: HTMLElement): Promise<void> {
  root.replaceChildren(el('div', { className: 'loading-shell', text: 'Loading WRSM...' }));

  const [healthResult, sessionResult] = await Promise.allSettled([getHealth(), getSession()]);
  const health = healthResult.status === 'fulfilled' ? healthResult.value : null;
  const session = sessionResult.status === 'fulfilled' ? sessionResult.value : null;
  const csrfToken = session ? readCsrfToken(session) : null;
  const error = healthResult.status === 'rejected'
    ? healthResult.reason instanceof Error ? healthResult.reason.message : 'WRSM health failed'
    : undefined;

  renderShell(root, health, csrfToken, error);
  renderIcons();
}

import { getMods, setModEnabled, type ModInfo, type ModsState } from '../api';
import { append, el, emptyState, errorState, inFlightGuard, readOnlyNotice, tableScroll, type ViewContext, workspace } from '../dom';

function formatBytes(value: number): string {
  if (!Number.isFinite(value) || value < 0) {
    return '0 B';
  }

  const units = ['B', 'KB', 'MB', 'GB'];
  let size = value;
  let unit = 0;
  while (size >= 1024 && unit < units.length - 1) {
    size /= 1024;
    unit += 1;
  }

  return `${unit === 0 ? size.toFixed(0) : size.toFixed(1)} ${units[unit]}`;
}

function formatDate(value: string | null): string {
  if (!value) {
    return 'Unknown';
  }

  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? 'Unknown' : date.toLocaleString();
}

function renderCompanions(mod: ModInfo): string {
  if (!mod.companionFiles.length) {
    return 'None';
  }

  return mod.companionFiles.join(', ');
}

function renderNexusCell(mod: ModInfo): HTMLElement {
  if (!mod.nexusUrl || mod.nexusModId === null) {
    return el('span', { text: 'Unlinked' });
  }

  return el('a', {
    text: `Nexus #${mod.nexusModId}`,
    attrs: {
      href: mod.nexusUrl,
      target: '_blank',
      rel: 'noreferrer'
    }
  });
}

function renderModsTable(state: ModsState, context: ViewContext, output: HTMLElement): HTMLElement {
  if (!state.mods.length) {
    return emptyState('No .pak mods found.');
  }

  const table = el('table', { className: 'data-table' });
  const thead = el('thead');
  const header = el('tr');
  for (const heading of ['Mod', 'State', 'Size', 'Companions', 'Installed', 'Nexus', 'Actions']) {
    append(header, el('th', { text: heading }));
  }
  append(thead, header);

  const tbody = el('tbody');
  for (const mod of state.mods) {
    const action = el('button', {
      className: 'button button--small',
      text: mod.enabled ? 'Disable' : 'Enable'
    });
    action.type = 'button';
    action.disabled = !context.csrfToken;

    const runAction = inFlightGuard([action], async () => {
      if (!context.csrfToken) {
        return;
      }

      output.textContent = `${mod.enabled ? 'Disabling' : 'Enabling'} ${mod.fileName}...`;
      try {
        await setModEnabled(mod.fileName, !mod.enabled, context.csrfToken);
        output.textContent = `${mod.displayName} ${mod.enabled ? 'disabled' : 'enabled'}.`;
        context.refresh();
      } catch (error) {
        output.textContent = error instanceof Error ? error.message : 'Mod update failed';
      }
    });
    action.addEventListener('click', runAction);

    const row = el('tr');
    append(
      row,
      el('td', {}, el('strong', { text: mod.displayName }), el('br'), el('span', { className: 'meta', text: mod.fileName })),
      el('td', { text: mod.enabled ? 'Enabled' : 'Disabled' }),
      el('td', { text: formatBytes(mod.sizeBytes) }),
      el('td', { text: renderCompanions(mod) }),
      el('td', { text: formatDate(mod.installedUtc) }),
      el('td', {}, renderNexusCell(mod)),
      el('td', {}, action)
    );
    append(tbody, row);
  }

  append(table, thead, tbody);
  return tableScroll(table);
}

export async function renderModsView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('Mods');
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });

  async function refreshMods(): Promise<void> {
    try {
      const state = await getMods();
      const directory = state.modDirectory
        ? el('p', { className: 'state', text: state.modDirectory })
        : emptyState('Game directory is not configured.');
      const children = [
        readOnlyNotice(context.csrfToken, 'Write access is not available for mod management.'),
        directory,
        renderModsTable(state, context, output),
        output
      ].filter((child): child is HTMLElement => child !== null);
      root.replaceChildren(...children);
    } catch (error) {
      root.replaceChildren(errorState(error instanceof Error ? error.message : 'Mods unavailable'));
    }
  }

  root.addEventListener('wrsm:view-refresh', () => {
    void refreshMods();
  });

  await refreshMods();
  return root;
}

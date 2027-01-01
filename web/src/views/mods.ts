import { getMods, installMod, removeMod, setModEnabled, type ModInfo, type ModsState } from '../api';
import { captureServerGuard, confirmAction } from '../confirmDialog';
import { append, el, emptyState, errorState, inFlightGuard, readOnlyNotice, tableScroll, type ViewContext, workspace } from '../dom';
import { errorMessage, formatBytes, PENDING_GAME_GATE, readApiFailure, readGameGate, type GameGate } from './viewSupport';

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

type ModsTableHooks = {
  // The view reloads itself once a change went through.
  refresh: () => void;
  // Every control that changes a mod is handed over so the view can lock it while the game is up.
  register: (control: HTMLButtonElement) => void;
  // The mods whose change is still on its way.
  pending: Set<string>;
  guard: () => ReturnType<typeof captureServerGuard>;
  owner: HTMLElement;
  // The request finished: the view re-applies its current lock instead of the state at click time.
  onSettled: () => void;
};

function renderModsTable(state: ModsState, context: ViewContext, output: HTMLElement, hooks: ModsTableHooks): HTMLElement {
  if (!state.mods.length) {
    return emptyState('No .pak mods found.');
  }

  const table = el('table', { className: 'data-table mods-table' });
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
    action.disabled = true;
    action.dataset.mod = mod.fileName;
    hooks.register(action);

    const runAction = inFlightGuard([action], async () => {
      if (!context.csrfToken) {
        return;
      }

      const serverId = hooks.guard()?.serverId;
      hooks.pending.add(mod.fileName);
      output.textContent = `${mod.enabled ? 'Disabling' : 'Enabling'} ${mod.fileName}...`;
      try {
        await setModEnabled(mod.fileName, !mod.enabled, context.csrfToken, serverId);
        output.textContent = `${mod.displayName} ${mod.enabled ? 'disabled' : 'enabled'}.`;
        hooks.pending.delete(mod.fileName);
        hooks.refresh();
      } catch (error) {
        output.textContent = error instanceof Error ? error.message : 'Mod update failed';
      } finally {
        hooks.pending.delete(mod.fileName);
      }
    }, undefined, hooks.onSettled);
    action.addEventListener('click', runAction);

    const remove = el('button', { className: 'button button--small', text: 'Remove', attrs: { type: 'button', 'aria-label': `Remove ${mod.displayName}` } });
    remove.disabled = true;
    remove.dataset.mod = mod.fileName;
    hooks.register(remove);
    remove.addEventListener('click', inFlightGuard([remove, action], async () => {
      const serverGuard = hooks.guard();
      const confirmed = await confirmAction({
        message: `Remove ${mod.displayName}?\n\nIts files are deleted from the server: ${[mod.fileName, ...mod.companionFiles].join(', ')}.`,
        confirmLabel: 'Remove mod',
        destructive: true,
        owner: hooks.owner,
        ...(serverGuard ? { serverGuard } : {})
      });
      if (!confirmed || !context.csrfToken) {
        return;
      }

      hooks.pending.add(mod.fileName);
      output.textContent = `Removing ${mod.fileName}...`;
      try {
        await removeMod(mod.fileName, context.csrfToken, serverGuard?.serverId);
        output.textContent = `${mod.displayName} removed.`;
      } finally {
        hooks.pending.delete(mod.fileName);
      }
      hooks.refresh();
    }, (error) => {
      output.textContent = errorMessage(error, 'Mod removal failed');
    }, hooks.onSettled));

    const row = el('tr');
    append(
      row,
      el('td', {}, el('strong', { text: mod.displayName }), el('br'), el('span', { className: 'meta', text: mod.fileName })),
      el('td', { text: mod.enabled ? 'Enabled' : 'Disabled' }),
      el('td', { text: formatBytes(mod.sizeBytes) }),
      el('td', { text: renderCompanions(mod) }),
      el('td', { text: formatDate(mod.installedUtc) }),
      el('td', {}, renderNexusCell(mod)),
      el('td', {}, el('div', { className: 'inline-controls' }, action, remove))
    );
    append(tbody, row);
  }

  append(table, thead, tbody);
  return tableScroll(table);
}

// The server's "Already installed: ..." refusal, which the admin can answer; null for every other failure.
function alreadyInstalled(error: unknown): string | null {
  const failure = readApiFailure(error);
  return failure?.status === 409 && failure.detail.startsWith('Already installed:') ? failure.detail : null;
}

export async function renderModsView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('Mods');
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  const stateLine = el('p', { className: 'state state--readonly', attrs: { role: 'status' } });
  stateLine.hidden = true;
  const pending = new Set<string>();
  let controls: HTMLButtonElement[] = [];
  let installing = false;
  let gate: GameGate = PENDING_GAME_GATE;
  let hasDirectory = false;
  let gateToken = 0;
  let loadToken = 0;

  // The server refuses a mod change while the game is up, so the toggles are not offered then.
  function applyGate(): void {
    const message = gate.message ?? '';
    if (stateLine.textContent !== message) {
      stateLine.textContent = message;
    }
    stateLine.hidden = !gate.message;
    for (const control of controls) {
      // A mod whose change is still on its way stays locked, also in a table that was rebuilt in the meantime.
      control.disabled = !context.csrfToken || gate.locked || pending.has(control.dataset.mod ?? '');
    }
    install.disabled = !context.csrfToken || gate.locked || installing || !hasDirectory;
  }

  const serverGuard = () => captureServerGuard(context);
  const picker = el('input', { attrs: { type: 'file', accept: '.pak,.zip', 'aria-label': 'Mod file' } });
  picker.hidden = true;
  const install = el('button', { className: 'button button--small', text: 'Install mod', attrs: { type: 'button' } });
  install.disabled = true;
  install.addEventListener('click', () => picker.click());
  picker.addEventListener('change', () => {
    const file = picker.files?.[0];
    // Cleared so that choosing the same file again is a change again.
    picker.value = '';
    if (file) {
      void installFile(file);
    }
  });

  async function installFile(file: File): Promise<void> {
    if (!context.csrfToken || installing) {
      return;
    }

    installing = true;
    // Tells the shell to keep this view, where the result will be shown, if the selected server changes meanwhile.
    install.dataset.inFlight = 'true';
    applyGate();
    const guard = serverGuard();
    try {
      output.textContent = `Installing ${file.name} (${formatBytes(file.size)})...`;
      try {
        await installMod(file, false, context.csrfToken, guard?.serverId);
      } catch (error) {
        const installed = alreadyInstalled(error);
        if (!installed) {
          throw error;
        }

        output.textContent = '';
        const confirmed = await confirmAction({
          message: `${installed}\n\nReplace with ${file.name}?`,
          confirmLabel: 'Replace mod',
          destructive: true,
          owner: root,
          ...(guard ? { serverGuard: guard } : {})
        });
        if (!confirmed) {
          return;
        }

        output.textContent = `Installing ${file.name} (${formatBytes(file.size)})...`;
        await installMod(file, true, context.csrfToken, guard?.serverId);
      }

      output.textContent = `${file.name} installed.`;
      context.refresh(root);
    } catch (error) {
      output.textContent = readApiFailure(error)?.detail ?? errorMessage(error, 'Mod install failed');
    } finally {
      installing = false;
      delete install.dataset.inFlight;
      applyGate();
    }
  }

  async function refreshGate(): Promise<void> {
    const token = ++gateToken;
    const next = await readGameGate('change mods');
    if (token === gateToken) {
      gate = next;
      applyGate();
    }
  }

  async function refreshMods(): Promise<void> {
    const token = ++loadToken;
    void refreshGate();
    try {
      const state = await getMods();
      if (token !== loadToken) {
        return;
      }

      controls = [];
      hasDirectory = Boolean(state.modDirectory);
      const directory = state.modDirectory
        ? el('p', { className: 'state', text: state.modDirectory })
        : emptyState('Game directory is not configured.');
      const children = [
        readOnlyNotice(context.csrfToken, 'Write access is not available for mod management.'),
        stateLine,
        el('div', { className: 'mods-toolbar' }, directory, install, picker),
        renderModsTable(state, context, output, {
          refresh: () => context.refresh(root),
          register: (control) => controls.push(control),
          pending,
          guard: serverGuard,
          owner: root,
          onSettled: applyGate
        }),
        output
      ].filter((child): child is HTMLElement => child !== null);
      root.replaceChildren(...children);
      applyGate();
    } catch (error) {
      if (token === loadToken) {
        controls = [];
        root.replaceChildren(errorState(error instanceof Error ? error.message : 'Mods unavailable'));
      }
    }
  }

  root.addEventListener('wrsm:view-refresh', () => {
    void refreshMods();
  });
  // The mods on disk and the state of the game change while the view sits cached.
  root.addEventListener('wrsm:view-resume', () => {
    void refreshMods();
  });

  await refreshMods();
  return root;
}

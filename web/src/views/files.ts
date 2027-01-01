import { getWorldConfig, updateWorldConfig, type WorldConfigFile, type WorldWriteOptions } from '../api';
import { captureServerGuard, confirmAction } from '../confirmDialog';
import {
  append,
  el,
  emptyState,
  errorState,
  inFlightGuard,
  mayRebuildOnRefresh,
  readOnlyNotice,
  setDirty,
  type ViewContext,
  workspace
} from '../dom';
import {
  errorMessage,
  isStaleFileConflict,
  PENDING_GAME_GATE,
  readApiFailure,
  readGameGate,
  retryFlag,
  showFailureWithAction,
  showOutcome,
  withoutRetryHint,
  type ApiFailure,
  type GameGate
} from './viewSupport';

type EditorControls = {
  // False once the file cannot be edited safely: missing, unreadable, or unreadable after a save.
  editable: boolean;
  textarea: HTMLTextAreaElement;
  save: HTMLButtonElement;
};

type RenderedEditor = {
  id: string;
  element: HTMLElement;
  controls: EditorControls;
};

type EditorHooks = {
  onSaveFailed: () => void;
  onReload: (id: string) => void;
  // Whether the game gate currently forbids edits; read when an editor re-applies its own lock.
  isLocked: () => boolean;
};

function formatJson(value: Record<string, unknown> | null): string {
  return value === null ? '' : JSON.stringify(value, null, 2);
}

function isEditable(file: WorldConfigFile): boolean {
  return file.exists && file.readable !== false && file.content !== null;
}

// The one place that decides whether an editor can be typed into and saved.
function applyEditorLock(controls: EditorControls, context: ViewContext, gateLocked: boolean): void {
  const writable = context.csrfToken !== null && controls.editable;
  controls.textarea.disabled = !writable;
  controls.textarea.readOnly = gateLocked;
  controls.save.disabled = !writable || gateLocked;
}

function statusChip(file: WorldConfigFile): HTMLElement {
  if (file.exists && file.readable === false) {
    return el('span', { className: 'status-chip status-chip--warn', text: 'Unreadable' });
  }

  return file.exists
    ? el('span', { className: 'status-chip status-chip--ok', text: 'Found' })
    : el('span', { className: 'status-chip status-chip--warn', text: 'Missing' });
}

function fileProblem(file: WorldConfigFile): HTMLElement | null {
  if (file.exists && file.readable === false) {
    return errorState(file.error || `${file.name} could not be read.`);
  }

  if (!file.exists) {
    return emptyState(file.error || `${file.name} does not exist yet. Start the server once so the game creates it.`);
  }

  return null;
}

// A ServerDescription.json whose WorldIslandId names no world in this install (409), or whose worlds could not be read
// to check (503), is refused until the save is forced. The refusal names the override; the admin decides here.
function forceConfirmation(failure: ApiFailure | null): { reason: string; question: string } | null {
  if (!failure || (failure.status !== 409 && failure.status !== 503) || retryFlag(failure.detail) !== 'force') {
    return null;
  }

  const reason = withoutRetryHint(failure.detail);
  const question = failure.status === 503
    ? `${reason}\n\nIf the WorldIslandId does not match an existing world, the game creates a new world. Save anyway?`
    : `${reason}\n\nSave anyway?`;
  return { reason, question };
}

function renderConfigEditor(
  file: WorldConfigFile,
  context: ViewContext,
  output: HTMLElement,
  hooks: EditorHooks
): RenderedEditor {
  const editor = el('section', { className: 'config-editor' });
  const header = el('div', { className: 'config-editor__header' });
  const title = el('div', { className: 'config-editor__title' });
  append(
    title,
    el('strong', { text: file.name }),
    el('span', { text: file.path })
  );
  const chip = statusChip(file);
  append(header, title, chip);

  const textarea = el('textarea', {
    className: 'config-editor__textarea',
    attrs: {
      'aria-label': `${file.name} JSON`
    }
  });
  textarea.value = formatJson(file.content ?? (file.exists ? null : {}));
  textarea.spellcheck = false;
  // What the file held when it was loaded or last saved; the editor is dirty while the text differs from it.
  let savedText = textarea.value;
  const syncDirty = (): void => setDirty(editor, textarea.value !== savedText);
  textarea.addEventListener('input', syncDirty);

  // Every editor has a Save button, so the file is part of its name.
  const save = el('button', { className: 'button button--primary', text: 'Save', attrs: { 'aria-label': `Save ${file.name}` } });
  save.type = 'button';
  const controls: EditorControls = { editable: isEditable(file), textarea, save };

  // expectedPath pins each save to the file this editor was loaded from, so a server switch cannot redirect it;
  // expectedVersion pins it to the contents that were loaded, so a change made elsewhere is never overwritten silently.
  let loadedPath = file.path;
  let loadedVersion = file.version ?? null;
  save.addEventListener('click', inFlightGuard([save], async () => {
    if (!context.csrfToken) {
      return;
    }

    let content: unknown;
    try {
      content = JSON.parse(textarea.value);
    } catch (error) {
      showOutcome(output, errorMessage(error, 'Invalid JSON'), true);
      return;
    }

    if (!content || typeof content !== 'object' || Array.isArray(content)) {
      showOutcome(output, 'Config JSON must be an object.', true);
      return;
    }

    let force = false;
    const serverGuard = captureServerGuard(context);
    for (;;) {
      const guards: WorldWriteOptions = force
        ? { expectedVersion: loadedVersion, force: true }
        : { expectedVersion: loadedVersion };
      try {
        const saved = await updateWorldConfig(file.id, content as Record<string, unknown>, context.csrfToken, loadedPath, guards);
        loadedPath = saved.path || loadedPath;
        loadedVersion = saved.version ?? null;
        if (!isEditable(saved)) {
          // The write went through but the file cannot be read back. There is no version to guard the next save with
          // and nothing true to show in the editor (an empty object would read as the file's contents), so the editor
          // is locked until the file is reloaded.
          controls.editable = false;
          applyEditorLock(controls, context, hooks.isLocked());
          chip.replaceWith(statusChip(saved));
          savedText = textarea.value;
          syncDirty();
          showFailureWithAction(
            output,
            saved.error || `${saved.name} was saved, but it could not be read back.`,
            'Reload',
            () => hooks.onReload(file.id)
          );
          return;
        }

        textarea.value = formatJson(saved.content);
        savedText = textarea.value;
        syncDirty();
        showOutcome(output, `${saved.name} saved.`);
        return;
      } catch (error) {
        const confirmation = force ? null : forceConfirmation(readApiFailure(error));
        if (!confirmation) {
          throw error;
        }

        if (!await confirmAction({ message: confirmation.question, confirmLabel: 'Save anyway', destructive: true, owner: editor, serverGuard })) {
          showOutcome(output, confirmation.reason, true);
          return;
        }

        force = true;
      }
    }
  }, (error) => {
    const message = errorMessage(error, 'Config save failed');
    if (isStaleFileConflict(readApiFailure(error))) {
      showFailureWithAction(output, message, 'Reload', () => hooks.onReload(file.id));
    } else {
      showOutcome(output, message, true);
    }

    hooks.onSaveFailed();
  }, () => applyEditorLock(controls, context, hooks.isLocked())));

  append(editor, header, fileProblem(file), textarea, el('div', { className: 'settings-actions' }, save));
  return { id: file.id, element: editor, controls };
}

export async function renderFilesView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('Files');
  const stateLine = el('p', { className: 'state state--readonly', attrs: { role: 'status' } });
  stateLine.hidden = true;
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  const content = el('div', { className: 'config-editor-list' });
  let gate: GameGate = PENDING_GAME_GATE;
  let editors: RenderedEditor[] = [];
  let loadToken = 0;
  let gateToken = 0;

  append(content, emptyState('Loading config files...'));
  append(root, readOnlyNotice(context.csrfToken, 'Write access is not available for config files.'), stateLine, content, output);

  function applyGate(): void {
    stateLine.textContent = gate.message ?? '';
    stateLine.hidden = !gate.message;
    for (const { controls } of editors) {
      applyEditorLock(controls, context, gate.locked);
    }
  }

  async function refreshGate(): Promise<void> {
    const token = ++gateToken;
    const next = await readGameGate('edit config files');
    if (token !== gateToken) {
      return;
    }

    gate = next;
    applyGate();
  }

  const hooks: EditorHooks = {
    isLocked: () => gate.locked,
    onSaveFailed: () => {
      void refreshGate();
    },
    onReload: (id) => {
      void reloadFile(id);
    }
  };

  async function load(): Promise<void> {
    const token = ++loadToken;
    void refreshGate();
    try {
      const config = await getWorldConfig();
      if (token !== loadToken) {
        return;
      }

      editors = [];
      if (config.files.length === 0) {
        content.replaceChildren(errorState('No config files found for the selected server.'));
        return;
      }

      editors = config.files.map((file) => renderConfigEditor(file, context, output, hooks));
      content.replaceChildren(
        ...(config.worldDescriptionError ? [errorState(config.worldDescriptionError)] : []),
        ...editors.map((editor) => editor.element)
      );
      applyGate();
    } catch (error) {
      if (token === loadToken) {
        editors = [];
        content.replaceChildren(errorState(errorMessage(error, 'Config files unavailable')));
      }
    }
  }

  // Re-reads the files and swaps in a fresh editor for the one that went stale, so edits in the other editors survive.
  async function reloadFile(id: string): Promise<void> {
    const token = loadToken;
    try {
      const config = await getWorldConfig();
      if (token !== loadToken) {
        return;
      }

      const next = config.files.find((candidate) => candidate.id === id);
      const index = editors.findIndex((editor) => editor.id === id);
      const current = editors[index];
      if (!next || !current) {
        await load();
        showOutcome(output, 'Config files reloaded.');
        return;
      }

      const replacement = renderConfigEditor(next, context, output, hooks);
      current.element.replaceWith(replacement.element);
      editors[index] = replacement;
      applyGate();
      showOutcome(output, `${next.name} reloaded.`);
    } catch (error) {
      showOutcome(output, errorMessage(error, 'Config files unavailable'), true);
    }
  }

  // A refresh the editors did not ask for does not rebuild one that holds edits the admin has not saved.
  root.addEventListener('wrsm:view-refresh', (event) => {
    if (mayRebuildOnRefresh(event, root)) {
      void load();
    }
  });
  root.addEventListener('wrsm:view-resume', () => {
    void refreshGate();
  });

  void load();
  return root;
}

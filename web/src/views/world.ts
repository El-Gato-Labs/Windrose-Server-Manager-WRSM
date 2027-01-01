import {
  getWorldSettings,
  updateWorldSettings,
  type WorldBoolParameter,
  type WorldFloatParameter,
  type WorldSettingsState,
  type WorldTagParameter
} from '../api';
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
  showFailureWithAction,
  showOutcome,
  type GameGate
} from './viewSupport';

type FormHooks = {
  onSaved: (saved: WorldSettingsState) => void;
  onSaveFailed: () => void;
  onReload: () => void;
  // The request finished: the view re-applies its current lock to the form instead of the state at click time.
  onSettled: () => void;
};

function parameterLabel(parameter: { label: string; tagName: string }): string {
  return parameter.label || parameter.tagName;
}

function renderBooleanParameter(parameter: WorldBoolParameter): HTMLElement {
  const label = el('label', { className: 'check-control world-setting-toggle' });
  const input = el('input', {
    attrs: {
      type: 'checkbox',
      'data-world-bool-key': parameter.key,
      'aria-label': parameterLabel(parameter)
    }
  });
  input.checked = parameter.value;
  append(label, input, el('span', { text: parameterLabel(parameter) }));
  return label;
}

function renderFloatParameter(parameter: WorldFloatParameter): HTMLElement {
  const field = el('label', { className: 'settings-field world-setting-field' });
  const input = el('input', {
    attrs: {
      type: 'number',
      step: '0.1',
      min: '0',
      max: '20',
      'data-world-float-key': parameter.key,
      'aria-label': parameterLabel(parameter)
    }
  });
  input.value = String(parameter.value);
  append(field, el('span', { text: parameterLabel(parameter) }), input);
  return field;
}

function optionLabel(option: string): string {
  const leaf = option.split('.').at(-1) ?? option;
  return leaf.replace(/([a-z])([A-Z])/g, '$1 $2');
}

function renderTagParameter(parameter: WorldTagParameter): HTMLElement {
  const field = el('label', { className: 'settings-field world-setting-field' });
  const select = el('select', {
    attrs: {
      'data-world-tag-key': parameter.key,
      'aria-label': parameterLabel(parameter)
    }
  });
  for (const option of parameter.options) {
    const node = el('option', { text: optionLabel(option), attrs: { value: option } });
    if (option === parameter.selectedTagName) {
      node.selected = true;
    }
    select.append(node);
  }
  append(field, el('span', { text: parameterLabel(parameter) }), select);
  return field;
}

function collectWorldUpdate(form: HTMLFormElement): {
  boolParameters: Record<string, boolean>;
  floatParameters: Record<string, number>;
  tagParameters: Record<string, string>;
} {
  const boolParameters: Record<string, boolean> = {};
  const floatParameters: Record<string, number> = {};
  const tagParameters: Record<string, string> = {};

  for (const input of form.querySelectorAll<HTMLInputElement>('input[data-world-bool-key]')) {
    const key = input.dataset.worldBoolKey;
    if (key) {
      boolParameters[key] = input.checked;
    }
  }

  for (const input of form.querySelectorAll<HTMLInputElement>('input[data-world-float-key]')) {
    const key = input.dataset.worldFloatKey;
    const value = Number(input.value);
    if (key && Number.isFinite(value)) {
      floatParameters[key] = value;
    }
  }

  for (const select of form.querySelectorAll<HTMLSelectElement>('select[data-world-tag-key]')) {
    const key = select.dataset.worldTagKey;
    if (key) {
      tagParameters[key] = select.value;
    }
  }

  return { boolParameters, floatParameters, tagParameters };
}

function setFormLocked(form: HTMLElement, locked: boolean): void {
  for (const control of form.querySelectorAll<HTMLInputElement | HTMLSelectElement | HTMLButtonElement>('input, select, button')) {
    control.disabled = locked;
  }
}

function renderSettingsForm(
  settings: WorldSettingsState,
  context: ViewContext,
  output: HTMLElement,
  hooks: FormHooks
): HTMLFormElement {
  const form = el('form', { className: 'settings-form world-settings-form' });
  const hasBooleans = settings.boolParameters.length > 0;
  const hasFloats = settings.floatParameters.length > 0;
  const hasTags = settings.tagParameters.length > 0;

  if (hasBooleans) {
    append(
      form,
      el('section', { className: 'settings-group world-settings-group' },
        el('h3', { text: 'Gameplay' }),
        ...settings.boolParameters.map(renderBooleanParameter)
      )
    );
  }

  if (hasFloats) {
    append(
      form,
      el('section', { className: 'settings-group world-settings-group' },
        el('h3', { text: 'Multipliers' }),
        ...settings.floatParameters.map(renderFloatParameter)
      )
    );
  }

  if (hasTags) {
    append(
      form,
      el('section', { className: 'settings-group world-settings-group' },
        el('h3', { text: 'Difficulty' }),
        ...settings.tagParameters.map(renderTagParameter)
      )
    );
  }

  const save = el('button', { className: 'button button--primary', text: 'Save world settings' });
  save.type = 'submit';
  save.disabled = true;
  append(form, el('div', { className: 'settings-actions' }, save));

  // The form is dirty while what it holds differs from what was loaded; a saved form is rebuilt from the saved file.
  const loaded = JSON.stringify(collectWorldUpdate(form));
  const syncDirty = (): void => setDirty(form, JSON.stringify(collectWorldUpdate(form)) !== loaded);
  form.addEventListener('input', syncDirty);
  form.addEventListener('change', syncDirty);

  const submit = inFlightGuard([save], async () => {
    if (!context.csrfToken) {
      return;
    }

    // expectedPath pins the save to the file this form was loaded from, so a server switch cannot redirect it;
    // expectedVersion pins it to the contents that were loaded, so a change made elsewhere is never overwritten silently.
    // A successful save hands back the new version and the form is rebuilt from it.
    const saved = await updateWorldSettings(
      collectWorldUpdate(form),
      context.csrfToken,
      settings.path,
      { expectedVersion: settings.version ?? null }
    );
    hooks.onSaved(saved);
    showOutcome(output, 'World settings saved.');
  }, (error) => {
    const message = errorMessage(error, 'World settings save failed');
    if (isStaleFileConflict(readApiFailure(error))) {
      showFailureWithAction(output, message, 'Reload', hooks.onReload);
    } else {
      showOutcome(output, message, true);
    }

    hooks.onSaveFailed();
  }, hooks.onSettled);

  form.addEventListener('submit', (event) => {
    event.preventDefault();
    submit();
  });

  return form;
}

export async function renderWorldView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('World');
  const stateLine = el('p', { className: 'state state--readonly', attrs: { role: 'status' } });
  stateLine.hidden = true;
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  const content = el('div');
  let gate: GameGate = PENDING_GAME_GATE;
  let form: HTMLFormElement | null = null;
  let loadToken = 0;
  let gateToken = 0;

  append(content, emptyState('Loading world settings...'));
  append(root, readOnlyNotice(context.csrfToken, 'Write access is not available for world settings.'), stateLine, content, output);

  function applyGate(): void {
    stateLine.textContent = gate.message ?? '';
    stateLine.hidden = !gate.message;
    if (form) {
      setFormLocked(form, !context.csrfToken || gate.locked);
    }
  }

  async function refreshGate(): Promise<void> {
    const token = ++gateToken;
    const next = await readGameGate('change world settings');
    if (token !== gateToken) {
      return;
    }

    gate = next;
    applyGate();
  }

  function showSettings(settings: WorldSettingsState): void {
    form = null;
    if (!settings.exists) {
      content.replaceChildren(errorState(settings.error || 'WorldDescription.json was not found for the selected server.'));
      return;
    }

    if (settings.readable === false) {
      content.replaceChildren(errorState(settings.error || 'WorldDescription.json could not be read.'));
      return;
    }

    if (
      settings.boolParameters.length === 0 &&
      settings.floatParameters.length === 0 &&
      settings.tagParameters.length === 0
    ) {
      content.replaceChildren(emptyState('No editable world settings found.'));
      return;
    }

    form = renderSettingsForm(settings, context, output, {
      onSaved: showSettings,
      onSaveFailed: () => {
        void refreshGate();
      },
      onReload: () => {
        void reload();
      },
      onSettled: applyGate
    });
    content.replaceChildren(form);
    applyGate();
  }

  async function load(): Promise<boolean> {
    const token = ++loadToken;
    void refreshGate();
    try {
      const settings = await getWorldSettings();
      if (token === loadToken) {
        showSettings(settings);
      }

      return true;
    } catch (error) {
      if (token === loadToken) {
        form = null;
        content.replaceChildren(errorState(errorMessage(error, 'World settings unavailable')));
      }

      return false;
    }
  }

  // The file changed after the form loaded: re-read it so the next save is checked against what is on disk now.
  async function reload(): Promise<void> {
    if (await load()) {
      showOutcome(output, 'World settings reloaded.');
    }
  }

  // A refresh the form did not ask for does not rebuild it while it holds edits the admin has not saved.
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

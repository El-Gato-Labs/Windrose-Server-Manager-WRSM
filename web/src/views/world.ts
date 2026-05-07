import {
  getWorldSettings,
  updateWorldSettings,
  type WorldBoolParameter,
  type WorldFloatParameter,
  type WorldSettingsState,
  type WorldTagParameter
} from '../api';
import { append, el, emptyState, errorState, inFlightGuard, readOnlyNotice, type ViewContext, workspace } from '../dom';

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

function renderSettingsForm(settings: WorldSettingsState, context: ViewContext, output: HTMLElement): HTMLElement {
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

  const save = el('button', { className: 'button', text: 'Save world settings' });
  save.type = 'submit';
  save.disabled = !context.csrfToken || (!hasBooleans && !hasFloats && !hasTags);
  append(form, el('div', { className: 'settings-actions' }, save));

  form.addEventListener('submit', (event) => {
    event.preventDefault();
    void inFlightGuard([save], async () => {
      if (!context.csrfToken) {
        return;
      }

      try {
        const saved = await updateWorldSettings(collectWorldUpdate(form), context.csrfToken);
        form.replaceWith(renderSettingsForm(saved, context, output));
        output.textContent = 'World settings saved.';
      } catch (error) {
        output.textContent = error instanceof Error ? error.message : 'World settings save failed';
      }
    })();
  });

  return form;
}

export async function renderWorldView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('World');
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  const content = el('div');

  append(content, emptyState('Loading world settings...'));
  append(root, readOnlyNotice(context.csrfToken, 'Write access is not available for world settings.'), content, output);

  void getWorldSettings()
    .then((settings) => {
      if (!settings.exists) {
        content.replaceChildren(errorState('WorldDescription.json was not found for the selected server.'));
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

      content.replaceChildren(renderSettingsForm(settings, context, output));
    })
    .catch((error: unknown) => {
      content.replaceChildren(errorState(error instanceof Error ? error.message : 'World settings unavailable'));
    });

  return root;
}

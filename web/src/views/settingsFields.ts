import type { SettingsUpdate } from '../api';
import { el } from '../dom';

type FieldControl = HTMLInputElement | HTMLSelectElement;

export type SelectOption = {
  value: string;
  label: string;
  disabled?: boolean;
};

export type FieldHandle<C extends FieldControl = FieldControl> = {
  row: HTMLElement;
  control: C;
  // A hidden field is not part of the form: validation, dirty tracking and the payload all skip it.
  setHidden: (hidden: boolean) => void;
};

type RegisteredField = {
  handle: FieldHandle;
  isDirty: () => boolean;
  validate: () => boolean;
  apply: (patch: SettingsUpdate) => void;
};

export type SettingsFormModel = {
  text: (options: TextOptions) => FieldHandle<HTMLInputElement>;
  integer: (options: IntegerOptions) => FieldHandle<HTMLInputElement>;
  time: (options: TimeOptions) => FieldHandle<HTMLInputElement>;
  checkbox: (options: CheckboxOptions) => FieldHandle<HTMLInputElement>;
  select: (options: SelectFieldOptions) => FieldHandle<HTMLSelectElement>;
  minutesList: (options: MinutesListOptions) => FieldHandle<HTMLInputElement>;
  isDirty: () => boolean;
  // Validates every visible field, marking the invalid ones; returns the first invalid control, or null when all pass.
  validate: () => FieldControl | null;
  // Only the fields whose value differs from what the server last reported.
  buildPatch: () => SettingsUpdate;
};

type CommonOptions = {
  label: string;
  ariaLabel?: string;
  // How validation messages name the field; defaults to the label.
  name?: string;
};

type TextOptions = CommonOptions & {
  value: string;
  type?: 'text' | 'password';
  maxLength?: number;
  autocomplete?: string;
  placeholder?: string;
  validate?: (value: string) => string | null;
  apply: (patch: SettingsUpdate, value: string) => void;
  // Wraps the bare input, for example with a picker or visibility button.
  decorate?: (input: HTMLInputElement) => HTMLElement;
};

type IntegerOptions = CommonOptions & {
  value: number;
  min: number;
  max: number;
  apply: (patch: SettingsUpdate, value: number) => void;
};

type TimeOptions = CommonOptions & {
  value: string;
  apply: (patch: SettingsUpdate, value: string) => void;
};

type CheckboxOptions = CommonOptions & {
  checked: boolean;
  apply: (patch: SettingsUpdate, value: boolean) => void;
};

type SelectFieldOptions = CommonOptions & {
  value: string;
  options: SelectOption[];
  apply: (patch: SettingsUpdate, value: string) => void;
  onChange?: (value: string) => void;
};

type MinutesListOptions = CommonOptions & {
  value: number[];
  min: number;
  max: number;
  maxCount: number;
  apply: (patch: SettingsUpdate, value: number[]) => void;
};

export const patchSection = {
  gameServer: (patch: SettingsUpdate) => (patch.gameServer ??= {}),
  operations: (patch: SettingsUpdate) => (patch.operations ??= {}),
  watchdog: (patch: SettingsUpdate) => ((patch.operations ??= {}).watchdog ??= {}),
  scheduledRestart: (patch: SettingsUpdate) => ((patch.operations ??= {}).scheduledRestart ??= {}),
  backups: (patch: SettingsUpdate) => (patch.backups ??= {}),
  alerts: (patch: SettingsUpdate) => (patch.alerts ??= {}),
  updates: (patch: SettingsUpdate) => (patch.updates ??= {})
};

export function validateWholeNumber(value: string, min: number, max: number, label: string): string | null {
  const text = value.trim();
  if (!/^-?\d+$/.test(text)) {
    return `${label} must be a whole number between ${min} and ${max}.`;
  }

  const number = Number(text);
  return number < min || number > max ? `${label} must be between ${min} and ${max}.` : null;
}

export function validateMaxLength(value: string, max: number, label: string): string | null {
  return value.length > max ? `${label} must be ${max} characters or fewer.` : null;
}

export type MinutesListResult = {
  minutes: number[];
  error: string | null;
};

/** Reads "10, 5, 1" style text: whole numbers separated by commas or spaces, largest first. */
export function parseMinutesList(text: string, min: number, max: number, maxCount: number, label: string): MinutesListResult {
  const parts = text.split(/[\s,]+/).filter((part) => part.length > 0);
  const invalid = `${label} must be 1 to ${maxCount} whole numbers between ${min} and ${max}.`;
  if (parts.length < 1 || parts.length > maxCount) {
    return { minutes: [], error: invalid };
  }

  const minutes: number[] = [];
  for (const part of parts) {
    if (!/^\d+$/.test(part)) {
      return { minutes: [], error: invalid };
    }

    const value = Number(part);
    if (value < min || value > max) {
      return { minutes: [], error: invalid };
    }

    minutes.push(value);
  }

  if (new Set(minutes).size !== minutes.length) {
    return { minutes: [], error: `${label} cannot repeat a value.` };
  }

  return { minutes: minutes.sort((first, second) => second - first), error: null };
}

export function formatMinutesList(minutes: number[]): string {
  return [...minutes].sort((first, second) => second - first).join(', ');
}

let fieldSequence = 0;

/**
 * Tracks the settings form: which fields changed, which are invalid, and the minimal update payload.
 * `onChange` runs after any control edit so the view can refresh its save state.
 */
export function createSettingsFormModel(onChange: () => void): SettingsFormModel {
  const registered: RegisteredField[] = [];

  function register<C extends FieldControl>(
    control: C,
    options: CommonOptions,
    layout: 'field' | 'check',
    content: HTMLElement,
    behavior: {
      current: () => string;
      validate?: () => string | null;
      apply: (patch: SettingsUpdate) => void;
    }
  ): FieldHandle<C> {
    const errorId = `settings-error-${++fieldSequence}`;
    const error = el('p', { className: 'settings-error', attrs: { id: errorId } });
    error.hidden = true;
    control.setAttribute('aria-label', options.ariaLabel ?? options.label);

    const labelText = el('span', { text: options.label });
    const label = layout === 'check'
      ? el('label', { className: 'settings-check' }, content, labelText)
      : el('label', { className: 'settings-field' }, labelText, content);
    const row = el('div', { className: layout === 'check' ? 'settings-row settings-row--check' : 'settings-row' }, label, error);
    const initial = behavior.current();
    const handle: FieldHandle<C> = {
      row,
      control,
      setHidden: (hidden) => {
        row.hidden = hidden;
      }
    };

    function showError(message: string | null): boolean {
      if (message) {
        control.setAttribute('aria-invalid', 'true');
        control.setAttribute('aria-describedby', errorId);
        error.textContent = message;
        error.hidden = false;
      } else {
        control.removeAttribute('aria-invalid');
        control.removeAttribute('aria-describedby');
        error.textContent = '';
        error.hidden = true;
      }

      return message === null;
    }

    const validate = (): boolean => showError(behavior.validate ? behavior.validate() : null);
    const changed = (): void => {
      validate();
      onChange();
    };
    control.addEventListener('input', changed);
    control.addEventListener('change', changed);

    registered.push({
      handle: handle as FieldHandle,
      isDirty: () => behavior.current() !== initial,
      validate,
      apply: behavior.apply
    });
    return handle;
  }

  function active(): RegisteredField[] {
    return registered.filter((field) => !field.handle.row.hidden);
  }

  return {
    text(options) {
      const input = el('input');
      input.type = options.type ?? 'text';
      input.value = options.value;
      if (options.autocomplete) {
        input.setAttribute('autocomplete', options.autocomplete);
      }
      if (options.placeholder) {
        input.placeholder = options.placeholder;
      }

      const maxLength = options.maxLength;
      return register(input, options, 'field', options.decorate ? options.decorate(input) : input, {
        current: () => input.value,
        validate: () => {
          const custom = options.validate?.(input.value) ?? null;
          if (custom) {
            return custom;
          }

          return maxLength === undefined ? null : validateMaxLength(input.value, maxLength, options.name ?? options.label);
        },
        apply: (patch) => options.apply(patch, input.value)
      });
    },

    integer(options) {
      const input = el('input');
      input.type = 'number';
      input.min = String(options.min);
      input.max = String(options.max);
      input.value = String(options.value);
      return register(input, options, 'field', input, {
        current: () => input.value,
        validate: () => validateWholeNumber(input.value, options.min, options.max, options.name ?? options.label),
        apply: (patch) => options.apply(patch, Number(input.value))
      });
    },

    time(options) {
      const input = el('input');
      input.type = 'time';
      input.value = options.value;
      return register(input, options, 'field', input, {
        current: () => input.value,
        validate: () => /^\d{2}:\d{2}$/.test(input.value) ? null : `${options.name ?? options.label} must be a time of day.`,
        apply: (patch) => options.apply(patch, input.value)
      });
    },

    checkbox(options) {
      const input = el('input');
      input.type = 'checkbox';
      input.checked = options.checked;
      return register(input, options, 'check', input, {
        current: () => String(input.checked),
        apply: (patch) => options.apply(patch, input.checked)
      });
    },

    select(options) {
      const select = el('select');
      for (const option of options.options) {
        const element = el('option', { text: option.label, attrs: { value: option.value } });
        element.disabled = option.disabled === true;
        select.append(element);
      }
      select.value = options.value;
      select.addEventListener('change', () => options.onChange?.(select.value));
      return register(select, options, 'field', select, {
        current: () => select.value,
        apply: (patch) => options.apply(patch, select.value)
      });
    },

    minutesList(options) {
      const input = el('input');
      input.type = 'text';
      input.inputMode = 'numeric';
      input.value = formatMinutesList(options.value);
      const parse = () => parseMinutesList(input.value, options.min, options.max, options.maxCount, options.name ?? options.label);
      return register(input, options, 'field', input, {
        // Order and spacing are not a change; the same set of minutes is the same setting.
        current: () => {
          const parsed = parse();
          return parsed.error ? input.value : formatMinutesList(parsed.minutes);
        },
        validate: () => parse().error,
        apply: (patch) => options.apply(patch, parse().minutes)
      });
    },

    isDirty: () => active().some((field) => field.isDirty()),

    validate() {
      let first: FieldControl | null = null;
      for (const field of active()) {
        if (!field.validate() && first === null) {
          first = field.handle.control;
        }
      }

      return first;
    },

    buildPatch() {
      const patch: SettingsUpdate = {};
      for (const field of active()) {
        if (field.isDirty()) {
          field.apply(patch);
        }
      }

      return patch;
    }
  };
}

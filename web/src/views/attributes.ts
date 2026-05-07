import {
  readPlayerAttribute,
  type Player
} from '../api';
import { append, el, inFlightGuard, type ViewContext } from '../dom';

const readableAttributes = ['Health', 'Stamina'] as const;

function attributeOptions(playerName: string): HTMLSelectElement {
  const select = el('select', { attrs: { 'aria-label': `Attribute name for ${playerName}` } });
  for (const value of readableAttributes) {
    select.append(el('option', { text: value, attrs: { value } }));
  }
  return select;
}

async function readCurrentAttribute(
  action: () => Promise<{ success?: boolean; message: string }>,
  output: HTMLElement,
  currentValue: HTMLInputElement
): Promise<void> {
  output.textContent = 'Reading value...';
  try {
    const result = await action();
    if (result.success === false) {
      currentValue.value = '';
      output.textContent = result.message || 'Attribute read failed';
      return;
    }

    currentValue.value = result.message || '';
    output.textContent = result.message || 'Current value read';
  } catch (error) {
    currentValue.value = '';
    output.textContent = error instanceof Error ? error.message : 'Attribute read failed';
  }
}

function renderControls(playerName: string, context: ViewContext, output: HTMLElement): HTMLElement {
  const disabled = !context.csrfToken;
  const form = el('form', { className: 'attribute-form' });
  const attribute = attributeOptions(playerName);
  const currentValue = el('input', { attrs: { 'aria-label': `Current attribute value for ${playerName}`, readonly: true } });
  currentValue.type = 'text';
  attribute.disabled = disabled;

  const read = el('button', { className: 'button button--small', text: 'Read' });
  read.type = 'button';
  read.disabled = disabled;
  const controls = [attribute, currentValue, read];

  read.addEventListener('click', inFlightGuard(controls, async () => {
    if (!context.csrfToken) {
      return;
    }
    await readCurrentAttribute(
      () => readPlayerAttribute(playerName, attribute.value, context.csrfToken as string),
      output,
      currentValue
    );
  }));

  append(
    form,
    el('label', {}, el('span', { text: 'Attribute' }), attribute),
    el('label', {}, el('span', { text: 'Current value' }), currentValue),
    el('div', { className: 'inline-controls' }, read)
  );
  return form;
}

export function renderPlayerAttributes(player: Player, context: ViewContext, output: HTMLElement): HTMLElement {
  const details = el('details', { className: 'player-attributes' });
  append(
    details,
    el('summary', { text: 'Attributes' }),
    renderControls(player.name, context, output)
  );
  return details;
}

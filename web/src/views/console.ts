import { getConsoleCommands, sendRcon, type ConsoleCommand } from '../api';
import { append, el, emptyState, errorState, inFlightGuard, readOnlyNotice, tableScroll, type ViewContext, workspace } from '../dom';

function commandTable(commands: ConsoleCommand[]): HTMLElement {
  if (commands.length === 0) {
    return emptyState('No console commands reported.');
  }

  const table = el('table', { className: 'data-table' });
  append(
    table,
    el(
      'thead',
      {},
      el(
        'tr',
        {},
        el('th', { text: 'Command' }),
        el('th', { text: 'Usage' }),
        el('th', { text: 'Category' }),
        el('th', { text: 'Description' })
      )
    ),
    el(
      'tbody',
      {},
      ...commands.map((command) => el(
        'tr',
        {},
        el('th', { text: command.name }),
        el('td', { text: command.usage }),
        el('td', { text: command.category }),
        el('td', { text: command.description })
      ))
    )
  );
  return tableScroll(table);
}

async function submitCommand(command: string, csrfToken: string, output: HTMLElement): Promise<void> {
  output.textContent = 'Sending command...';
  try {
    const result = await sendRcon(command, csrfToken);
    output.textContent = result.message || (result.success ? 'Command completed' : 'Command failed');
  } catch (error) {
    output.textContent = error instanceof Error ? error.message : 'Command failed';
  }
}

function commandForm(context: ViewContext, output: HTMLElement): HTMLElement {
  const form = el('form', { className: 'command-form' });
  const label = el('label');
  const input = el('input', { attrs: { 'aria-label': 'RCON command' } });
  input.type = 'text';
  input.disabled = !context.csrfToken;
  append(label, el('span', { text: 'RCON command' }), input);

  const submit = el('button', { className: 'button', text: 'Send' });
  submit.type = 'submit';
  submit.disabled = !context.csrfToken;

  const submitGuard = inFlightGuard([submit, input], async () => {
    const command = input.value.trim();
    if (!context.csrfToken || !command) {
      return;
    }
    await submitCommand(command, context.csrfToken, output);
  });

  form.addEventListener('submit', (event) => {
    event.preventDefault();
    submitGuard();
  });

  append(form, label, submit);
  return form;
}

export async function renderConsoleView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('Console');
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  const commandSlot = el('div');

  append(commandSlot, emptyState('Loading command catalog...'));

  append(
    root,
    readOnlyNotice(context.csrfToken, 'Write access is not available for console commands.'),
    commandForm(context, output),
    output,
    commandSlot
  );

  let requestId = 0;
  async function refreshCommands(): Promise<void> {
    const currentRequest = ++requestId;
    try {
      const commands = await getConsoleCommands();
      if (currentRequest !== requestId) {
        return;
      }
      commandSlot.replaceChildren(commandTable(commands));
    } catch (error: unknown) {
      if (currentRequest !== requestId) {
        return;
      }
      commandSlot.replaceChildren(errorState(error instanceof Error ? error.message : 'Command catalog unavailable'));
    }
  }

  root.addEventListener('wrsm:view-resume', () => {
    void refreshCommands();
  });

  void refreshCommands();

  return root;
}

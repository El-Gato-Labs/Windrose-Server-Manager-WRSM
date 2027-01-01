import { createElement as createLucideElement, Eraser, Pause, Play, type IconNode } from 'lucide';
import { getConsoleCommands, sendRcon, type ConsoleCommand } from '../api';
import { openConsoleStream, type ConsoleSource, type ConsoleStreamConnection, type ConsoleStreamState } from '../consoleStream';
import { append, el, emptyState, errorState, inFlightGuard, readOnlyNotice, tableScroll, type ViewContext } from '../dom';
import { errorMessage, readApiFailure } from './viewSupport';

export const CONSOLE_MAX_LINES = 2000;
export const CONSOLE_HISTORY_KEY = 'wrsm-console-history';
export const CONSOLE_HISTORY_LIMIT = 50;

const SCROLL_BOTTOM_TOLERANCE_PX = 24;

type LineKind = 'log' | 'status' | 'command' | 'response' | 'error' | 'hint';

type ConsoleLine = {
  kind: LineKind;
  text: string;
  node: HTMLElement;
};

const sourceOptions: ReadonlyArray<{ value: ConsoleSource; label: string }> = [
  { value: 'game', label: 'Game log' },
  { value: 'events', label: 'WindrosePlus events' }
];

const stateLabels: Record<ConsoleStreamState, string> = {
  connecting: 'Connecting',
  connected: 'Connected',
  reconnecting: 'Reconnecting',
  unavailable: 'Unavailable'
};

function readHistory(): string[] {
  try {
    const storage = window.localStorage;
    const raw = typeof storage?.getItem === 'function' ? storage.getItem(CONSOLE_HISTORY_KEY) : null;
    if (!raw) {
      return [];
    }

    const parsed: unknown = JSON.parse(raw);
    if (!Array.isArray(parsed)) {
      return [];
    }

    return parsed
      .filter((entry): entry is string => typeof entry === 'string' && entry.length > 0)
      .slice(-CONSOLE_HISTORY_LIMIT);
  } catch {
    return [];
  }
}

function writeHistory(entries: string[]): void {
  try {
    const storage = window.localStorage;
    if (typeof storage?.setItem === 'function') {
      storage.setItem(CONSOLE_HISTORY_KEY, JSON.stringify(entries));
    }
  } catch {
    // Command history is a convenience; blocked storage must not break the console.
  }
}

function commonPrefix(values: string[]): string {
  let prefix = values[0] ?? '';
  for (const value of values) {
    while (!value.startsWith(prefix)) {
      prefix = prefix.slice(0, -1);
    }
  }
  return prefix;
}

function iconButton(label: string, node: IconNode): HTMLButtonElement {
  const button = el('button', { className: 'icon-button', attrs: { 'aria-label': label, title: label } });
  button.type = 'button';
  setButtonIcon(button, node);
  return button;
}

function setButtonIcon(button: HTMLButtonElement, node: IconNode): void {
  const svg = createLucideElement(node);
  svg.setAttribute('aria-hidden', 'true');
  button.replaceChildren(svg);
}

function commandTable(commands: ConsoleCommand[], onPick: (command: ConsoleCommand) => void): HTMLElement {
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
      ...commands.map((command) => {
        const nameButton = el('button', { className: 'command-name', text: command.name });
        nameButton.type = 'button';
        const row = el(
          'tr',
          { className: 'command-row' },
          el('th', {}, nameButton),
          el('td', { text: command.usage }),
          el('td', { text: command.category }),
          el('td', { text: command.description })
        );
        row.addEventListener('click', () => onPick(command));
        return row;
      })
    )
  );
  return tableScroll(table);
}

export async function renderConsoleView(context: ViewContext): Promise<HTMLElement> {
  const root = el('section', { className: 'workspace console-view', attrs: { 'aria-label': 'Console' } });

  let source: ConsoleSource = 'game';
  let commands: ConsoleCommand[] = [];
  let filterText = '';
  let autoscroll = true;
  let scrollQueued = false;
  let lastScrollTop = 0;
  let connection: ConsoleStreamConnection | null = null;
  const lines: ConsoleLine[] = [];
  const history = readHistory();
  let historyIndex = history.length;
  let draft = '';

  const output = el('div', {
    className: 'console-output',
    attrs: { role: 'log', 'aria-live': 'off', 'aria-label': 'Console output', tabindex: 0 }
  });

  function matchesFilter(text: string): boolean {
    return filterText === '' || text.toLowerCase().includes(filterText);
  }

  function scrollToBottom(): void {
    output.scrollTop = output.scrollHeight;
    lastScrollTop = output.scrollTop;
  }

  function scheduleScroll(): void {
    if (!autoscroll || scrollQueued) {
      return;
    }

    scrollQueued = true;
    const run = (): void => {
      scrollQueued = false;
      if (autoscroll) {
        scrollToBottom();
      }
    };
    if (typeof window.requestAnimationFrame === 'function') {
      window.requestAnimationFrame(run);
    } else {
      run();
    }
  }

  function appendLine(kind: LineKind, text: string): void {
    const node = el('div', { className: `console-line console-line--${kind}`, text });
    node.hidden = !matchesFilter(text);
    output.appendChild(node);
    lines.push({ kind, text, node });
    while (lines.length > CONSOLE_MAX_LINES) {
      lines.shift()?.node.remove();
    }

    scheduleScroll();
  }

  function removeLines(predicate: (line: ConsoleLine) => boolean): void {
    for (let index = lines.length - 1; index >= 0; index--) {
      const line = lines[index];
      if (line && predicate(line)) {
        line.node.remove();
        lines.splice(index, 1);
      }
    }
  }

  function removeStreamedLines(): void {
    removeLines((line) => line.kind === 'log' || line.kind === 'status');
  }

  // Filtering is a view over the retained lines: hidden lines stay in the buffer and reappear when the filter
  // is cleared.
  function applyFilter(): void {
    for (const line of lines) {
      line.node.hidden = !matchesFilter(line.text);
    }
  }

  const stateLabel = el('span', { className: 'console-state', attrs: { role: 'status' } });
  function setState(state: ConsoleStreamState, detail?: string): void {
    stateLabel.className = `console-state console-state--${state}`;
    stateLabel.textContent = detail ? `${stateLabels[state]}: ${detail}` : stateLabels[state];
  }

  const autoscrollButton = iconButton('Pause autoscroll', Pause);
  function setAutoscroll(enabled: boolean): void {
    if (autoscroll === enabled) {
      return;
    }

    autoscroll = enabled;
    const label = enabled ? 'Pause autoscroll' : 'Resume autoscroll';
    autoscrollButton.setAttribute('aria-label', label);
    autoscrollButton.title = label;
    setButtonIcon(autoscrollButton, enabled ? Pause : Play);
    if (enabled) {
      scheduleScroll();
    }
  }

  autoscrollButton.addEventListener('click', () => setAutoscroll(!autoscroll));

  // Autoscroll pauses when the reader scrolls up and resumes once they are back at the bottom. Only upward
  // movement pauses it, so lines arriving between a programmatic scroll and its scroll event do not.
  output.addEventListener('scroll', () => {
    const top = output.scrollTop;
    const movedUp = top < lastScrollTop;
    lastScrollTop = top;
    const nearBottom = output.scrollHeight - top - output.clientHeight <= SCROLL_BOTTOM_TOLERANCE_PX;
    if (nearBottom) {
      setAutoscroll(true);
    } else if (movedUp) {
      setAutoscroll(false);
    }
  });

  const clearButton = iconButton('Clear output', Eraser);
  clearButton.addEventListener('click', () => {
    removeLines(() => true);
  });

  const filterInput = el('input', {
    className: 'console-filter',
    attrs: { type: 'search', placeholder: 'Filter', 'aria-label': 'Filter output', autocomplete: 'off' }
  });
  filterInput.addEventListener('input', () => {
    filterText = filterInput.value.trim().toLowerCase();
    applyFilter();
  });

  function startStream(): void {
    if (connection || !root.isConnected) {
      return;
    }

    // Every connection starts with a fresh backlog, so lines from an earlier connection are dropped to avoid
    // showing them twice.
    removeStreamedLines();
    setAutoscroll(true);
    connection = openConsoleStream(source, {
      onOpen: (reconnect) => {
        if (reconnect) {
          removeStreamedLines();
        }
      },
      onLine: (text) => appendLine('log', text),
      onStatus: (text) => appendLine('status', text),
      onState: setState
    });
  }

  function stopStream(): void {
    connection?.close();
    connection = null;
  }

  const sourceButtons = new Map<ConsoleSource, HTMLButtonElement>();
  const sourceGroup = el('div', { className: 'console-source', attrs: { role: 'group', 'aria-label': 'Log source' } });
  function syncSourceButtons(): void {
    for (const [value, button] of sourceButtons) {
      button.setAttribute('aria-pressed', String(value === source));
    }
  }

  for (const option of sourceOptions) {
    const button = el('button', { text: option.label });
    button.type = 'button';
    button.addEventListener('click', () => {
      if (option.value === source) {
        return;
      }

      source = option.value;
      syncSourceButtons();
      const wasStreaming = connection !== null;
      stopStream();
      removeStreamedLines();
      if (wasStreaming) {
        startStream();
      }
    });
    sourceButtons.set(option.value, button);
    sourceGroup.append(button);
  }
  syncSourceButtons();
  setState('connecting');

  const toolbar = el('div', { className: 'console-toolbar' });
  append(toolbar, sourceGroup, filterInput, autoscrollButton, clearButton, stateLabel);

  const form = el('form', { className: 'command-form console-input' });
  const input = el('input', {
    attrs: { 'aria-label': 'RCON command', autocomplete: 'off', autocapitalize: 'off', spellcheck: 'false' }
  });
  input.type = 'text';
  input.disabled = !context.csrfToken;
  const submit = el('button', { className: 'button', text: 'Send' });
  submit.type = 'submit';
  submit.disabled = !context.csrfToken;

  function setInputValue(value: string): void {
    input.value = value;
    input.setSelectionRange?.(value.length, value.length);
  }

  function recordHistory(command: string): void {
    if (history[history.length - 1] !== command) {
      history.push(command);
      if (history.length > CONSOLE_HISTORY_LIMIT) {
        history.splice(0, history.length - CONSOLE_HISTORY_LIMIT);
      }
      writeHistory(history);
    }

    historyIndex = history.length;
    draft = '';
  }

  function navigateHistory(direction: -1 | 1): boolean {
    const next = historyIndex + direction;
    if (next < 0 || next > history.length) {
      return false;
    }

    if (historyIndex === history.length) {
      draft = input.value;
    }

    historyIndex = next;
    setInputValue(next === history.length ? draft : history[next] ?? '');
    return true;
  }

  // Completes the command name being typed from the loaded catalog. Returns false when there is nothing to
  // complete so Tab keeps its normal focus behavior.
  function completeCommand(): boolean {
    const typed = input.value.trimStart();
    if (typed.length === 0 || /\s/.test(typed)) {
      return false;
    }

    const needle = typed.toLowerCase();
    const matches = [...new Set(commands.map((command) => command.name))]
      .filter((name) => name.toLowerCase().startsWith(needle));
    if (matches.length === 0) {
      return false;
    }

    const [only] = matches;
    if (matches.length === 1 && only) {
      setInputValue(`${only} `);
      return true;
    }

    const shared = commonPrefix(matches);
    if (shared.length > typed.length) {
      setInputValue(shared);
    }
    appendLine('hint', matches.join('   '));
    return true;
  }

  input.addEventListener('keydown', (event) => {
    if (event.isComposing || event.altKey || event.ctrlKey || event.metaKey) {
      return;
    }

    if (event.key === 'ArrowUp') {
      if (navigateHistory(-1)) {
        event.preventDefault();
      }
    } else if (event.key === 'ArrowDown') {
      if (navigateHistory(1)) {
        event.preventDefault();
      }
    } else if (event.key === 'Tab' && !event.shiftKey) {
      if (completeCommand()) {
        event.preventDefault();
      }
    }
  });

  const submitGuard = inFlightGuard([submit], async () => {
    const command = input.value.trim();
    if (!context.csrfToken || !command) {
      return;
    }

    recordHistory(command);
    setInputValue('');
    appendLine('command', `> ${command}`);
    try {
      const result = await sendRcon(command, context.csrfToken);
      const message = result.message || (result.success ? 'Command completed' : 'Command failed');
      appendLine(result.success ? 'response' : 'error', `${result.success ? '<' : '!'} ${message}`);
    } catch (error) {
      appendLine('error', `! ${error instanceof Error ? error.message : 'Command failed'}`);
    }
  });

  form.addEventListener('submit', (event) => {
    event.preventDefault();
    submitGuard();
  });
  append(form, el('span', { className: 'console-prompt', text: '>', attrs: { 'aria-hidden': 'true' } }), input, submit);

  function pickCommand(command: ConsoleCommand): void {
    if (input.disabled) {
      return;
    }

    historyIndex = history.length;
    setInputValue(command.usage);
    input.focus();
  }

  const commandSlot = el('div');
  append(commandSlot, emptyState('Loading command catalog...'));

  append(
    root,
    readOnlyNotice(context.csrfToken, 'Write access is not available for console commands.'),
    toolbar,
    output,
    form,
    commandSlot
  );

  let requestId = 0;
  async function refreshCommands(): Promise<void> {
    const currentRequest = ++requestId;
    try {
      const loaded = await getConsoleCommands();
      if (currentRequest !== requestId) {
        return;
      }
      commands = loaded;
      commandSlot.replaceChildren(commandTable(loaded, pickCommand));
    } catch (error: unknown) {
      if (currentRequest !== requestId) {
        return;
      }
      // WindrosePlus not answering is a failure the server names (503); it is shown as such instead of an empty catalog.
      const failure = readApiFailure(error);
      commandSlot.replaceChildren(errorState(
        failure?.detail || errorMessage(error, 'Command catalog unavailable')
      ));
    }
  }

  root.addEventListener('wrsm:view-activate', startStream);
  root.addEventListener('wrsm:view-pause', stopStream);
  root.addEventListener('wrsm:view-resume', () => {
    startStream();
    void refreshCommands();
  });

  void refreshCommands();

  return root;
}

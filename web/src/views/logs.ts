import { getAuditLog, getOperationLog, getRconLog, getSettings, type AuditEntry, type RconLogEntry } from '../api';
import { append, el, emptyState, errorState, tableScroll, workspace } from '../dom';
import { formatDateTime, formatEmbeddedIsoDateTimes } from '../time';

function auditTable(entries: AuditEntry[], timeZoneId?: string | null): HTMLElement {
  if (entries.length === 0) {
    return emptyState('No audit records.');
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
        el('th', { text: 'Time' }),
        el('th', { text: 'Admin' }),
        el('th', { text: 'Action' }),
        el('th', { text: 'Target' }),
        el('th', { text: 'Result' }),
        el('th', { text: 'Message' })
      )
    ),
    el(
      'tbody',
      {},
      ...entries.map((entry) => el(
        'tr',
        { attrs: { 'data-log-row': true } },
        el('td', { text: formatDateTime(entry.timestamp, timeZoneId), attrs: { title: entry.timestamp } }),
        el('td', { text: entry.admin }),
        el('td', { text: entry.action }),
        el('td', { text: entry.target }),
        el('td', { text: entry.success ? 'Success' : 'Failed' }),
        el('td', { text: entry.message })
      ))
    )
  );
  return tableScroll(table);
}

function rconTable(entries: RconLogEntry[], timeZoneId?: string | null): HTMLElement {
  if (entries.length === 0) {
    return emptyState('No RCON records.');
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
        el('th', { text: 'Time' }),
        el('th', { text: 'Command' }),
        el('th', { text: 'Status' }),
        el('th', { text: 'Message' })
      )
    ),
    el(
      'tbody',
      {},
      ...entries.map((entry) => el(
        'tr',
        { attrs: { 'data-log-row': true } },
        el('td', { text: formatDateTime(entry.timestamp, timeZoneId), attrs: { title: entry.timestamp ?? '' } }),
        el('td', { text: entry.command }),
        el('td', { text: entry.status }),
        el('td', { text: entry.message })
      ))
    )
  );
  return tableScroll(table);
}

function operationList(entries: string[], timeZoneId?: string | null): HTMLElement {
  const list = el('div', { className: 'log-list', attrs: { 'aria-label': 'Operation records' } });
  if (entries.length === 0) {
    append(list, emptyState('No operation records.'));
  } else {
    append(list, ...entries.map((entry) => el('p', { text: formatEmbeddedIsoDateTimes(entry, timeZoneId), attrs: { 'data-log-row': true } })));
  }
  return list;
}

function channelSection(channel: string, title: string, content: HTMLElement): HTMLElement {
  const section = el('section', { className: 'log-channel', attrs: { 'data-channel': channel } });
  append(section, el('h3', { text: title }), content);
  return section;
}

type LogFilters = {
  element: HTMLElement;
  // Shows the rows that match the search text and the channel that is selected now.
  apply: (sections: HTMLElement[]) => void;
};

// The controls live as long as the view: a reload of the logs replaces the sections, never the text typed or the channel chosen.
function createLogFilters(onChange: () => void): LogFilters {
  const controls = el('div', { className: 'control-bar' });
  const search = el('input', { attrs: { type: 'search', placeholder: 'Search logs', 'aria-label': 'Search logs' } }) as HTMLInputElement;
  const channel = el('select', { attrs: { 'aria-label': 'Log channel' } }) as HTMLSelectElement;
  for (const [value, label] of [
    ['all', 'All channels'],
    ['audit', 'Audit'],
    ['rcon', 'RCON'],
    ['operations', 'Operations']
  ]) {
    append(channel, el('option', { text: label, attrs: { value } }));
  }

  search.addEventListener('input', onChange);
  channel.addEventListener('change', onChange);
  append(controls, search, channel);

  return {
    element: controls,
    apply: (sections) => {
      const query = search.value.trim().toLowerCase();
      const selected = channel.value;
      for (const section of sections) {
        const inChannel = selected === 'all' || section.dataset.channel === selected;
        const rows = Array.from(section.querySelectorAll<HTMLElement>('[data-log-row]'));
        let visibleRows = 0;
        for (const row of rows) {
          row.hidden = query !== '' && !(row.textContent ?? '').toLowerCase().includes(query);
          if (!row.hidden) {
            visibleRows += 1;
          }
        }

        // A failed read stays in view whatever is typed: it is not a row that failed to match.
        const failed = section.querySelector('.state--error') !== null;
        section.hidden = !inChannel || (query !== '' && !failed && visibleRows === 0);
      }
    }
  };
}

export async function renderLogsView(): Promise<HTMLElement> {
  const root = workspace('Admin log');
  const content = el('div');
  const noMatch = emptyState('No records match.');
  noMatch.hidden = true;
  let sections: HTMLElement[] = [];
  let loadToken = 0;
  const filters = createLogFilters(applyFilters);
  append(content, emptyState('Loading logs...'));
  append(root, filters.element, content);

  function applyFilters(): void {
    filters.apply(sections);
    noMatch.hidden = sections.length === 0 || sections.some((section) => !section.hidden);
  }

  async function load(): Promise<void> {
    const token = ++loadToken;
    const [audit, rcon, operations, settings] = await Promise.allSettled([
      getAuditLog(),
      getRconLog(),
      getOperationLog(),
      getSettings()
    ]);
    if (token !== loadToken) {
      return;
    }

    const timeZoneId = settings.status === 'fulfilled'
      ? settings.value.backups.timeZoneId || settings.value.operations.scheduledRestart.timeZoneId
      : undefined;
    sections = [
      channelSection(
        'audit',
        'Audit',
        audit.status === 'fulfilled'
          ? auditTable(audit.value, timeZoneId)
          : errorState(audit.reason instanceof Error ? audit.reason.message : 'Audit log unavailable')
      ),
      channelSection(
        'rcon',
        'RCON',
        rcon.status === 'fulfilled'
          ? rconTable(rcon.value, timeZoneId)
          : errorState(rcon.reason instanceof Error ? rcon.reason.message : 'RCON log unavailable')
      ),
      channelSection(
        'operations',
        'Operations',
        operations.status === 'fulfilled'
          ? operationList(operations.value, timeZoneId)
          : errorState(operations.reason instanceof Error ? operations.reason.message : 'Operation log unavailable')
      )
    ];
    content.replaceChildren(...sections, noMatch);
    applyFilters();
  }

  // The logs grow while the view sits cached, so they are read again whenever it is shown or refreshed.
  root.addEventListener('wrsm:view-refresh', () => {
    void load();
  });
  root.addEventListener('wrsm:view-resume', () => {
    void load();
  });

  void load();
  return root;
}

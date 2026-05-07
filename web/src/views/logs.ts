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
        {},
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
        {},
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
    append(list, ...entries.map((entry) => el('p', { text: formatEmbeddedIsoDateTimes(entry, timeZoneId) })));
  }
  return list;
}

function channelSection(channel: string, title: string, content: HTMLElement): HTMLElement {
  const section = el('section', { className: 'log-channel', attrs: { 'data-channel': channel } });
  append(section, el('h3', { text: title }), content);
  return section;
}

function renderFilters(sections: HTMLElement[]): HTMLElement {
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

  const apply = (): void => {
    const query = search.value.trim().toLowerCase();
    const selected = channel.value;
    for (const section of sections) {
      const matchesChannel = selected === 'all' || section.dataset.channel === selected;
      const matchesQuery = !query || (section.textContent ?? '').toLowerCase().includes(query);
      section.hidden = !matchesChannel || !matchesQuery;
    }
  };
  search.addEventListener('input', apply);
  channel.addEventListener('change', apply);
  append(controls, search, channel);
  return controls;
}

export async function renderLogsView(): Promise<HTMLElement> {
  const root = workspace('Admin log');
  const content = el('div');
  append(content, emptyState('Loading logs...'));
  append(root, content);

  void Promise.allSettled([getAuditLog(), getRconLog(), getOperationLog(), getSettings()])
    .then(([audit, rcon, operations, settings]) => {
      const timeZoneId = settings.status === 'fulfilled'
        ? settings.value.backups.timeZoneId || settings.value.operations.scheduledRestart.timeZoneId
        : undefined;
      const sections = [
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
      content.replaceChildren(renderFilters(sections), ...sections);
    });

  return root;
}

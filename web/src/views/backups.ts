import { getBackups, runBackup, type BackupEntry, type BackupsState } from '../api';
import { append, el, emptyState, errorState, inFlightGuard, readOnlyNotice, tableScroll, type ViewContext, workspace } from '../dom';
import { formatDateTime } from '../time';

function renderProcessDetails(state: BackupsState): HTMLElement {
  const table = el('div', { className: 'detail-table', attrs: { role: 'table', 'aria-label': 'Backup process' } });
  const rows: Array<[string, string]> = [
    ['Runner', state.runner || 'WRSM native backup'],
    ['Backup directory', state.directory],
    ['Runner available', state.runnerAvailable ? 'Yes' : 'No'],
    ['Hourly task', state.hourlyTaskName],
    ['Daily task', state.dailyTaskName]
  ];

  for (const [label, value] of rows) {
    const row = el('div', { className: 'detail-row', attrs: { role: 'row' } });
    append(row, el('span', { text: label, attrs: { role: 'cell' } }), el('strong', { text: value, attrs: { role: 'cell' } }));
    append(table, row);
  }

  return table;
}

function renderBackupsTable(backups: BackupEntry[], timeZoneId?: string | null): HTMLElement {
  if (!backups.length) {
    return emptyState('No backups found.');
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
        el('th', { text: 'Backup' }),
        el('th', { text: 'Mode' }),
        el('th', { text: 'Created' }),
        el('th', { text: 'Source' }),
        el('th', { text: 'Note' })
      )
    ),
    el(
      'tbody',
      {},
      ...backups.map((backup) => el(
        'tr',
        {},
        el('th', { text: backup.name }),
        el('td', { text: backup.mode }),
        el('td', { text: formatDateTime(backup.createdAt, timeZoneId), attrs: { title: backup.createdAt ?? '' } }),
        el('td', { text: backup.sourceProfile ?? 'Unknown' }),
        el('td', { text: backup.note ?? '' })
      ))
    )
  );

  return tableScroll(table);
}

function renderControls(context: ViewContext, output: HTMLElement): HTMLElement {
  const controls = el('div', { className: 'control-bar' });
  const hourly = el('button', { className: 'button', text: 'Run hourly backup' });
  const daily = el('button', { className: 'button', text: 'Run daily backup' });
  hourly.type = 'button';
  daily.type = 'button';
  hourly.disabled = !context.csrfToken;
  daily.disabled = !context.csrfToken;

  const run = async (mode: 'Hourly' | 'Daily') => {
    if (!context.csrfToken) {
      return;
    }

    output.textContent = `Running ${mode.toLowerCase()} backup...`;
    try {
      const result = await runBackup(mode, context.csrfToken);
      output.textContent = result.message;
      context.refresh();
    } catch (error) {
      output.textContent = error instanceof Error ? error.message : 'Backup failed';
    }
  };

  hourly.addEventListener('click', inFlightGuard([hourly, daily], async () => run('Hourly')));
  daily.addEventListener('click', inFlightGuard([hourly, daily], async () => run('Daily')));
  append(controls, hourly, daily);
  return controls;
}

export async function renderBackupsView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('Backups');
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });

  async function refreshBackups(): Promise<void> {
    try {
      const state = await getBackups();
      const children = [
        readOnlyNotice(context.csrfToken, 'Write access is not available for backups.'),
        renderProcessDetails(state),
        renderControls(context, output),
        el('h3', { text: 'Backup history' }),
        renderBackupsTable(state.backups, state.timeZoneId),
        output
      ].filter((child): child is HTMLElement => child !== null);
      root.replaceChildren(...children);
    } catch (error) {
      root.replaceChildren(errorState(error instanceof Error ? error.message : 'Backups unavailable'));
    }
  }

  root.addEventListener('wrsm:view-refresh', () => {
    void refreshBackups();
  });

  await refreshBackups();
  return root;
}

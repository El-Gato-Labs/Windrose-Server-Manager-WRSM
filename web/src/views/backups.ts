import {
  backupDownloadUrl,
  checkBackupDownload,
  deleteBackup,
  getBackups,
  restoreBackup,
  runBackup,
  type BackupEntry,
  type BackupRestoreOptions,
  type BackupsState
} from '../api';
import {
  append,
  createExclusiveRunner,
  el,
  emptyState,
  errorState,
  icon,
  readOnlyNotice,
  rebuildKeepingFocus,
  startDownload,
  tableScroll,
  type ViewContext,
  workspace
} from '../dom';
import { captureServerGuard, confirmAction } from '../confirmDialog';
import { formatDateTime, formatDay } from '../time';
import {
  errorMessage,
  formatBytes,
  PENDING_GAME_GATE,
  readApiFailure,
  readGameGate,
  retryFlag,
  showOutcome,
  withoutRetryHint,
  type GameGate,
  type RetryFlag
} from './viewSupport';

const NO_WORLD_REASON = 'This backup has no world save data.';
const LIVE_COPY_REASON = 'Taken while the server was running.';

type RowControls = {
  download: HTMLAnchorElement;
  restore: HTMLButtonElement;
  remove: HTMLButtonElement;
  // The text on this row that explains a backup without world data; Restore points at it for assistive technology.
  noWorldReasonId: string;
  restoreLabel: string;
  // A backup without world save data can be downloaded or deleted but never restored.
  noWorld: boolean;
};

const MODE_LABELS: Record<string, string> = {
  Hourly: 'Hourly',
  Daily: 'Daily',
  Weekly: 'Weekly',
  Manual: 'Manual',
  PreUpdate: 'Before update',
  PreRestore: 'Before restore'
};

// Days are listed open, newest first, until this many backups are on show; older ones start folded.
const ROWS_OPEN_BY_DEFAULT = 12;

// A day of the list: its part of the table, with its heading row and the backups made on it.
type DayGroup = {
  key: string;
  body: HTMLTableSectionElement;
  heading: HTMLTableRowElement;
  toggle: HTMLButtonElement;
  count: HTMLElement;
  rows: Array<{ element: HTMLTableRowElement; mode: string }>;
};

let idSequence = 0;

// A backup whose type is only known from its folder (hourly, daily, weekly) is of the same type as one that recorded it.
function modeKey(mode: string): string {
  return Object.keys(MODE_LABELS).find((key) => key.toLowerCase() === mode.toLowerCase()) ?? mode;
}

function modeLabel(mode: string): string {
  return MODE_LABELS[modeKey(mode)] ?? mode;
}

// A restore the server refused because the backup is incomplete, comes from another install or belongs to a different
// world can be resent once the admin explicitly accepts that specific risk. Each refusal names its own override, so
// the question asked here is the one for the refusal that just came back, never a blanket "force".
function restoreQuestion(flag: RetryFlag, reason: string): string {
  if (flag === 'allowOtherInstall') {
    return /\bdoes not record which install\b/i.test(reason)
      ? `${reason}\n\nThis backup may have come from another install. Restore it here anyway?`
      : `${reason}\n\nThis backup came from another install. Restore it here anyway?`;
  }

  return `${reason}\n\nRestore it anyway?`;
}

function describeBackup(backup: BackupEntry, timeZoneId?: string | null): string {
  const created = formatDateTime(backup.createdAt, timeZoneId);
  const kind = modeLabel(backup.mode).toLowerCase();
  return created === 'Unknown' ? `${kind} backup ${backup.name}` : `${kind} backup from ${created}`;
}

function iconLink(label: string, iconName: string, href: string, focusKey: string): HTMLAnchorElement {
  const link = el('a', {
    className: 'icon-button',
    attrs: { href, download: '', title: label, 'aria-label': label, 'data-focus-key': focusKey }
  });
  append(link, icon(iconName));
  return link;
}

function iconAction(label: string, iconName: string, focusKey: string, className = ''): HTMLButtonElement {
  const control = el('button', {
    className: `icon-button${className ? ` ${className}` : ''}`,
    attrs: { title: label, 'aria-label': label, 'data-focus-key': focusKey }
  });
  control.type = 'button';
  append(control, icon(iconName));
  return control;
}

function hasNoWorld(backup: BackupEntry): boolean {
  return backup.hasWorld === false;
}

// A marker's explanation is also written out for screen readers, which do not announce a title attribute.
function marker(text: string, reason: string, className = 'status-chip', reasonId?: string): HTMLElement[] {
  return [
    el('span', { className, text, attrs: { title: reason } }),
    el('span', { className: 'sr-only', text: reason, attrs: { id: reasonId } })
  ];
}

function statusCell(backup: BackupEntry, noWorldReasonId: string): HTMLElement {
  const cell = el('td');
  const chips = el('div', { className: 'backup-status' });
  append(
    chips,
    backup.complete
      ? el('span', { className: 'status-chip status-chip--ok', text: 'Complete' })
      : el('span', { className: 'status-chip status-chip--warn', text: 'Incomplete' }),
    ...(hasNoWorld(backup) ? marker('No world', NO_WORLD_REASON, 'status-chip status-chip--warn', noWorldReasonId) : []),
    ...(backup.takenWhileRunning === true ? marker('Live copy', LIVE_COPY_REASON) : []),
    backup.legacy ? el('span', { className: 'status-chip', text: 'Legacy' }) : null
  );
  append(cell, chips);
  return cell;
}

function noteCell(backup: BackupEntry, showServer: boolean): HTMLElement {
  const cell = el('td', { className: 'backup-note' });
  append(
    cell,
    backup.note ? el('span', { text: backup.note }) : null,
    showServer && backup.serverName ? el('span', { className: 'meta backup-server', text: backup.serverName }) : null
  );
  return cell;
}

export async function renderBackupsView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('Backups');
  const lineId = `backups-${++idSequence}`;
  const stateLine = el('p', { className: 'state state--readonly', attrs: { role: 'status', id: `${lineId}-state` } });
  stateLine.hidden = true;
  // An interrupted restore needs the admin's attention before anything else on this page, so it sits above the controls.
  const recoveryLine = el('p', { className: 'state state--readonly recovery-notice', attrs: { id: `${lineId}-recovery` } });
  recoveryLine.hidden = true;
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  output.hidden = true;
  // The page is rebuilt inside `body`; the result line stays where it is, so a message (and an alert that was already
  // announced) is neither lost nor announced again by a refresh.
  const body = el('div');
  let backUpButton: HTMLButtonElement | null = null;
  let rows: RowControls[] = [];
  let gate: GameGate = PENDING_GAME_GATE;
  let recoveryBlocked = false;
  let recoveryText = '';
  let refreshToken = 0;
  let gateToken = 0;
  // What the admin chose to see; it outlives the reloads that rebuild the table.
  let modeFilter = '';
  const dayChoices = new Map<string, boolean>();

  const runner = createExclusiveRunner(root, applyControls);

  // Why Restore is unavailable for this row right now (null when it is available or only waiting on a transient lock),
  // and the element on the page that already says so in words.
  function restoreReason(row: RowControls): { text: string; describedBy: string | null } | null {
    if (row.noWorld) {
      return { text: NO_WORLD_REASON, describedBy: row.noWorldReasonId };
    }

    if (recoveryBlocked) {
      return { text: recoveryText, describedBy: recoveryLine.id };
    }

    return gate.locked ? { text: gate.message || 'Checking server state', describedBy: gate.message ? stateLine.id : null } : null;
  }

  // Control state is derived from session, in-flight work and the game gate, so a rebuilt table can never keep a stale one.
  function applyControls(): void {
    stateLine.textContent = gate.message ?? '';
    stateLine.hidden = !gate.message;
    const busy = runner.isBusy();
    const canWrite = context.csrfToken !== null && !busy;
    if (backUpButton) {
      backUpButton.disabled = !canWrite || recoveryBlocked;
      backUpButton.title = recoveryBlocked ? recoveryText : '';
    }

    for (const row of rows) {
      const reason = restoreReason(row);
      row.remove.disabled = !canWrite;
      row.restore.disabled = !canWrite || reason !== null;
      row.restore.title = reason?.text ?? row.restoreLabel;
      // A title is not announced; the reason is already on the page as text, so the button is described by that.
      if (reason?.describedBy) {
        row.restore.setAttribute('aria-describedby', reason.describedBy);
      } else {
        row.restore.removeAttribute('aria-describedby');
      }

      // A link cannot be disabled; while a backup action holds the backup lock a download would only wait behind it.
      if (busy) {
        row.download.setAttribute('aria-disabled', 'true');
      } else {
        row.download.removeAttribute('aria-disabled');
      }
    }
  }

  function applyRecovery(state: BackupsState): void {
    recoveryBlocked = state.recoveryBlocked === true;
    recoveryText = state.recoveryNotice || (recoveryBlocked ? 'Backups and restores are blocked.' : '');
    recoveryLine.textContent = recoveryText;
    recoveryLine.hidden = !recoveryText;
    recoveryLine.className = `state ${recoveryBlocked ? 'state--error' : 'state--readonly'} recovery-notice`;
    recoveryLine.setAttribute('role', recoveryBlocked ? 'alert' : 'status');
  }

  async function refreshGate(): Promise<void> {
    const token = ++gateToken;
    const next = await readGameGate('restore a backup');
    if (token !== gateToken) {
      return;
    }

    gate = next;
    applyControls();
  }

  // One backup action at a time; failures land in the output line instead of becoming unhandled rejections.
  function runExclusive(action: () => Promise<void>): () => void {
    return runner.guard(action, (error) => {
      showOutcome(output, errorMessage(error, 'Backup request failed'), true);
    });
  }

  // The restore replaced save data on disk, so every other cached view is stale. This view is the one the restore
  // belongs to: it refreshes in place and keeps its result line, wherever the admin has navigated meanwhile.
  function announceRestore(): void {
    if (context.serverChanged) {
      context.serverChanged({ keep: root });
      return;
    }

    context.refresh(root);
  }

  async function restore(backup: BackupEntry, timeZoneId?: string | null): Promise<void> {
    const csrfToken = context.csrfToken;
    if (!csrfToken) {
      return;
    }

    // One server for the whole restore, including the questions after a refusal.
    const serverGuard = captureServerGuard(context);
    const confirmed = await confirmAction({
      serverGuard,
      message: `Restore the ${describeBackup(backup, timeZoneId)}? Your current saves are backed up first. The server must be stopped.`,
      confirmLabel: 'Restore',
      destructive: true,
      owner: root
    });
    if (!confirmed) {
      return;
    }

    showOutcome(output, 'Restoring backup...');
    // Overrides accumulate across refusals: each one was confirmed on its own, and the server may raise the next.
    let options: BackupRestoreOptions = {};
    for (;;) {
      try {
        const result = await restoreBackup(backup.id, csrfToken, options);
        showOutcome(output, result.message);
        announceRestore();
        return;
      } catch (error) {
        const failure = readApiFailure(error);
        const flag = failure?.status === 409 ? retryFlag(failure.detail) : null;
        if (!failure || !flag || options[flag]) {
          throw error;
        }

        const reason = withoutRetryHint(failure.detail);
        if (!await confirmAction({ message: restoreQuestion(flag, reason), confirmLabel: 'Restore anyway', destructive: true, owner: root, serverGuard })) {
          showOutcome(output, reason, true);
          return;
        }

        options = { ...options, [flag]: true };
        showOutcome(output, 'Restoring backup...');
      }
    }
  }

  async function remove(backup: BackupEntry, timeZoneId?: string | null): Promise<void> {
    const csrfToken = context.csrfToken;
    if (!csrfToken) {
      return;
    }

    const confirmedDelete = await confirmAction({
      serverGuard: captureServerGuard(context),
      message: `Delete the ${describeBackup(backup, timeZoneId)}? This cannot be undone.`,
      confirmLabel: 'Delete backup',
      destructive: true,
      owner: root
    });
    if (!confirmedDelete) {
      return;
    }

    showOutcome(output, 'Deleting backup...');
    const result = await deleteBackup(backup.id, csrfToken);
    showOutcome(output, result.message, result.success === false);
    context.refresh(root);
  }

  // The server is asked first, so a refusal (signed out, backup gone, a restore holding the lock) is shown here instead
  // of arriving as a saved error file or a download that silently fails. The zip itself is then downloaded by the
  // browser, which streams it to disk with its own progress.
  async function download(backup: BackupEntry): Promise<void> {
    showOutcome(output, `Checking backup ${backup.name}...`);
    await checkBackupDownload(backup.id);
    startDownload(backupDownloadUrl(backup.id));
    showOutcome(output, `Download of backup ${backup.name} started.`);
  }

  function renderFolder(state: BackupsState): HTMLElement {
    const row = el('div', { className: 'detail-row' });
    append(row, el('span', { text: 'Backup folder' }), el('strong', { text: state.directory }));
    return el('div', { className: 'detail-table' }, row);
  }

  function renderControls(): HTMLElement {
    const bar = el('div', { className: 'control-bar' });
    const backUp = el('button', { className: 'button button--primary', text: 'Back up now', attrs: { 'data-focus-key': 'back-up-now' } });
    backUp.type = 'button';
    backUpButton = backUp;
    backUp.addEventListener('click', runExclusive(async () => {
      if (!context.csrfToken) {
        return;
      }

      showOutcome(output, 'Backing up...');
      const result = await runBackup('Manual', context.csrfToken);
      // A run that produced no usable backup (no world data, a copy the server was still writing) is a failure, not a result.
      showOutcome(output, result.message, !result.success);
      context.refresh(root);
    }));
    append(bar, backUp);
    return bar;
  }

  function renderTable(state: BackupsState): HTMLElement {
    if (!state.backups.length) {
      return emptyState('No backups found.');
    }

    // The roles are spelled out because the phone layout displays the table as cards, which drops the built-in ones.
    const table = el('table', { className: 'data-table backup-table', attrs: { role: 'table' } });
    const header = el('tr', { attrs: { role: 'row' } });
    for (const heading of ['Created', 'Type', 'Size', 'Status', 'Note']) {
      append(header, el('th', { text: heading, attrs: { role: 'columnheader', scope: 'col' } }));
    }
    append(header, el('th', { attrs: { role: 'columnheader', scope: 'col' } }, el('span', { className: 'sr-only', text: 'Actions' })));

    const days: DayGroup[] = [];
    // The server's name says something only where the list holds backups of more than one.
    const showServer = new Set(state.backups.map((backup) => backup.serverName)).size > 1;
    for (const backup of state.backups) {
      const day = formatDay(backup.createdAt, state.timeZoneId);
      let group = days.find((candidate) => candidate.key === day.key);
      if (!group) {
        group = createDayGroup(day, () => applyList(days));
        days.push(group);
      }
      const label = `backup ${backup.name}`;
      const downloadLink = iconLink(`Download ${label}`, 'download', backupDownloadUrl(backup.id), `${backup.id}:download`);
      const restoreButton = iconAction(`Restore ${label}`, 'rotate-ccw', `${backup.id}:restore`);
      const deleteButton = iconAction(`Delete ${label}`, 'trash-2', `${backup.id}:delete`, 'icon-button--danger');
      const noWorldReasonId = `backup-no-world-${++idSequence}`;
      rows.push({
        download: downloadLink,
        restore: restoreButton,
        remove: deleteButton,
        noWorldReasonId,
        restoreLabel: `Restore ${label}`,
        noWorld: hasNoWorld(backup)
      });

      downloadLink.addEventListener('click', (event) => {
        // A modified click (new tab, save as) or one while the backup lock is held is left to the browser or ignored;
        // a plain click goes through fetch so that the outcome can be shown.
        if (event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) {
          return;
        }

        event.preventDefault();
        runExclusive(async () => download(backup))();
      });
      restoreButton.addEventListener('click', runExclusive(async () => restore(backup, state.timeZoneId)));
      deleteButton.addEventListener('click', runExclusive(async () => remove(backup, state.timeZoneId)));

      group.rows.push({
        mode: modeKey(backup.mode),
        element: el(
          'tr',
          { className: 'backup-row', attrs: { role: 'row' } },
          el('td', { text: formatDateTime(backup.createdAt, state.timeZoneId), attrs: { title: backup.createdAt ?? '' } }),
          el('td', { text: modeLabel(backup.mode) }),
          el('td', { text: formatBytes(backup.sizeBytes) }),
          statusCell(backup, noWorldReasonId),
          noteCell(backup, showServer),
          el('td', {}, el('div', { className: 'row-actions' }, downloadLink, restoreButton, deleteButton))
        )
      });
    }

    append(table, el('thead', { attrs: { role: 'rowgroup' } }, header));
    for (const day of days) {
      for (const row of day.rows) {
        for (const cell of row.element.cells) {
          cell.setAttribute('role', 'cell');
        }
      }
      append(day.body, days.length > 1 ? day.heading : null, ...day.rows.map((row) => row.element));
      append(table, day.body);
    }

    const filters = renderFilters(state, () => applyList(days));
    applyList(days);
    return el('div', {}, filters, tableScroll(table));
  }

  function createDayGroup(day: { key: string; label: string }, changed: () => void): DayGroup {
    const count = el('span', { className: 'backup-day__count' });
    const toggle = el(
      'button',
      { className: 'backup-day__toggle', attrs: { type: 'button', 'data-focus-key': `day:${day.key}` } },
      el('span', { text: day.label }),
      count
    );
    toggle.addEventListener('click', () => {
      dayChoices.set(day.key, toggle.getAttribute('aria-expanded') !== 'true');
      changed();
    });
    const heading = el(
      'tr',
      { className: 'backup-day', attrs: { role: 'row' } },
      el('th', { attrs: { colspan: 6, scope: 'rowgroup', role: 'rowheader' } }, toggle)
    );
    return { key: day.key, body: el('tbody', { attrs: { role: 'rowgroup' } }), heading, toggle, count, rows: [] };
  }

  // Folds and filters in place. Every row stays in the table, so its buttons keep their state and their focus.
  function applyList(days: DayGroup[]): void {
    let shown = 0;
    let foldRest = false;
    for (const day of days) {
      const matching = day.rows.filter((row) => !modeFilter || row.mode === modeFilter);
      foldRest ||= shown > 0 && shown + matching.length > ROWS_OPEN_BY_DEFAULT;
      const open = days.length === 1 || (dayChoices.get(day.key) ?? !foldRest);
      shown += open ? matching.length : 0;
      day.heading.hidden = matching.length === 0;
      day.toggle.setAttribute('aria-expanded', String(open));
      day.count.textContent = matching.length === 1 ? '1 backup' : `${matching.length} backups`;
      for (const row of day.rows) {
        row.element.hidden = !open || !matching.includes(row);
      }
    }
  }

  function renderFilters(state: BackupsState, changed: () => void): HTMLElement | null {
    const modes = Array.from(new Set(state.backups.map((backup) => modeKey(backup.mode))));
    if (!modes.includes(modeFilter)) {
      modeFilter = '';
    }

    if (modes.length < 2) {
      return null;
    }

    const bar = el('div', { className: 'player-filter-bar', attrs: { role: 'group', 'aria-label': 'Backup type' } });
    const buttons = ['', ...modes].map((mode) => {
      const control = el('button', {
        className: 'button button--small player-filter',
        text: mode ? modeLabel(mode) : 'All',
        attrs: { type: 'button', 'data-focus-key': `filter:${mode}` }
      });
      control.addEventListener('click', () => {
        modeFilter = mode;
        mark();
        changed();
      });
      return { mode, control };
    });
    const mark = (): void => {
      for (const { mode, control } of buttons) {
        control.classList.toggle('player-filter--active', mode === modeFilter);
        control.setAttribute('aria-pressed', String(mode === modeFilter));
      }
    };
    mark();
    append(bar, ...buttons.map(({ control }) => control));
    return bar;
  }

  async function refreshBackups(): Promise<void> {
    const token = ++refreshToken;
    void refreshGate();
    try {
      const state = await getBackups();
      if (token !== refreshToken) {
        return;
      }

      backUpButton = null;
      rows = [];
      applyRecovery(state);
      const children = [
        recoveryLine,
        readOnlyNotice(context.csrfToken, 'Write access is not available for backups.'),
        stateLine,
        renderFolder(state),
        renderControls(),
        renderTable(state)
      ].filter((child): child is HTMLElement => child !== null);
      rebuildKeepingFocus(body, () => {
        body.replaceChildren(...children);
        applyControls();
      });
      root.dispatchEvent(new CustomEvent('wrsm:icons-needed', { bubbles: true }));
    } catch (error) {
      if (token === refreshToken) {
        // The last good page is replaced, but whatever the admin was last told stays.
        backUpButton = null;
        rows = [];
        body.replaceChildren(errorState(errorMessage(error, 'Backups unavailable')));
      }
    }
  }

  root.replaceChildren(body, output);
  root.addEventListener('wrsm:view-refresh', () => {
    void refreshBackups();
  });
  root.addEventListener('wrsm:view-resume', () => {
    void refreshBackups();
  });

  await refreshBackups();
  return root;
}

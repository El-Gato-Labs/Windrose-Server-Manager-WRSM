import { getPlayerHistory, getSettings, type PlayerHistory } from '../api';
import { append, el, emptyState, errorState, tableScroll } from '../dom';
import { formatDateTime } from '../time';
import { errorMessage } from './viewSupport';

const SHOWN_SESSIONS = 50;

export function formatPlayTime(seconds: number): string {
  const minutes = Math.max(0, Math.round(seconds / 60));
  return minutes < 60 ? `${minutes}m` : `${Math.floor(minutes / 60)}h ${minutes % 60}m`;
}

function historyTable(headings: string[], rows: string[][]): HTMLElement {
  return tableScroll(el(
    'table',
    { className: 'data-table' },
    el('thead', {}, el('tr', {}, ...headings.map((heading) => el('th', { text: heading })))),
    el('tbody', {}, ...rows.map((cells) => el('tr', {}, ...cells.map((cell) => el('td', { text: cell })))))
  ) as HTMLTableElement);
}

function buildHistory(history: PlayerHistory, timeZoneId: string | null): HTMLElement[] {
  if (!history.available) {
    return [emptyState('WindrosePlus has written no activity log for this server.')];
  }

  if (history.players.length === 0) {
    return [emptyState(`Nobody has joined in the last ${history.days} days.`)];
  }

  return [
    historyTable(
      ['Player', 'Play time', 'Sessions', 'Last seen'],
      history.players.map((player) => [
        player.name,
        formatPlayTime(player.totalSeconds),
        String(player.sessions),
        player.online ? 'Online' : formatDateTime(player.lastSeen, timeZoneId)
      ])
    ),
    el('h3', { text: 'Recent sessions' }),
    historyTable(
      ['Player', 'Joined', 'Left', 'Duration'],
      history.sessions.slice(0, SHOWN_SESSIONS).map((session) => [
        session.name,
        formatDateTime(session.joinedAt, timeZoneId),
        session.leftAt ? formatDateTime(session.leftAt, timeZoneId) : 'Online',
        formatPlayTime(session.durationSeconds)
      ])
    )
  ];
}

export type PlayerHistorySection = {
  element: HTMLElement;
  refresh: () => Promise<void>;
};

export function createPlayerHistory(): PlayerHistorySection {
  const heading = el('h3', { text: 'Play time' });
  const body = el('div');
  const element = el('section', { className: 'player-history', attrs: { 'aria-label': 'Player history' } });
  append(element, heading, body);
  let token = 0;

  return {
    element,
    refresh: async () => {
      const current = ++token;
      try {
        const [history, timeZoneId] = await Promise.all([
          getPlayerHistory(),
          getSettings().then((settings) => settings.operations.scheduledRestart.effectiveTimeZoneId, () => null)
        ]);
        if (current === token) {
          heading.textContent = `Play time, last ${history.days} days`;
          body.replaceChildren(...buildHistory(history, timeZoneId));
        }
      } catch (error) {
        if (current === token) {
          body.replaceChildren(errorState(errorMessage(error, 'Player history unavailable')));
        }
      }
    }
  };
}

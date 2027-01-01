import {
  getPlayers,
  inspectPlayer,
  setPlayerSpeed,
  type Player,
  type PlayerInspectKind
} from '../api';
import { formatCoordinates } from '../coordinates';
import {
  append,
  el,
  emptyState,
  errorState,
  inFlightGuard,
  readOnlyNotice,
  type ViewContext,
  workspace
} from '../dom';
import { createSlotList, createUpdateGate } from '../patch';
import { createPlayerHistory } from './playerHistory';
import { createRefreshNotice } from './viewSupport';

const PLAYERS_REFRESH_MS = 5000;
const HISTORY_EVERY_POLLS = 12;

type PlayerFilter = 'all' | 'online' | 'offline';

function coordinates(player: Player): string {
  return formatCoordinates(player);
}

function isPlayerOnline(player: Player): boolean {
  return player.online !== false;
}

function setText(target: HTMLElement, text: string): void {
  if (target.textContent !== text) {
    target.textContent = text;
  }
}

async function runPlayerAction(action: () => Promise<{ message: string }>, output: HTMLElement): Promise<void> {
  output.textContent = 'Sending request...';
  try {
    const result = await action();
    output.textContent = result.message || 'Request completed';
  } catch (error) {
    output.textContent = error instanceof Error ? error.message : 'Request failed';
  }
}

// A card is created once per player and then updated in place, so the field being typed in, an open list and a press
// in progress survive the poll that refreshes the position and status.
type PlayerCard = {
  element: HTMLElement;
  update: (player: Player) => void;
};

function createPlayerCard(initial: Player, context: ViewContext, output: HTMLElement): PlayerCard {
  let player = initial;
  const card = el('article', { className: 'player-card', attrs: { 'data-player-name': player.name } });
  const inspectKind = el('select', { attrs: { 'aria-label': `Inspect ${player.name}` } });
  for (const kind of ['position', 'health', 'stamina', 'info'] satisfies PlayerInspectKind[]) {
    append(inspectKind, el('option', { text: kind, attrs: { value: kind } }));
  }

  const inspectButton = el('button', { className: 'button button--small', text: 'Inspect' });
  inspectButton.type = 'button';

  const speed = el('input', { attrs: { 'aria-label': `Speed multiplier for ${player.name}` } });
  speed.type = 'number';
  speed.min = '0.1';
  speed.max = '10';
  speed.step = '0.1';
  speed.value = '1';

  const speedButton = el('button', { className: 'button button--small', text: 'Set speed' });
  speedButton.type = 'button';
  const rowControls = [inspectButton, speedButton, speed, inspectKind];
  inspectButton.addEventListener('click', inFlightGuard(rowControls, async () => {
    if (!context.csrfToken) {
      return;
    }
    if (!isPlayerOnline(player)) {
      output.textContent = `${player.name} is offline.`;
      return;
    }
    await runPlayerAction(
      () => inspectPlayer(player.name, inspectKind.value as PlayerInspectKind, context.csrfToken as string),
      output
    );
  }, undefined, () => update(player)));
  speedButton.addEventListener('click', inFlightGuard(rowControls, async () => {
    if (!context.csrfToken) {
      return;
    }
    if (!isPlayerOnline(player)) {
      output.textContent = `${player.name} is offline.`;
      return;
    }
    const multiplier = Math.min(10, Math.max(0.1, Number(speed.value) || 1));
    speed.value = String(multiplier);
    await runPlayerAction(() => setPlayerSpeed(player.name, multiplier, context.csrfToken as string), output);
  }, undefined, () => update(player)));

  const inspectControls = el('div', { className: 'inline-controls' }, inspectKind, inspectButton);
  const speedControls = el('div', { className: 'inline-controls' }, speed, speedButton);
  const chip = el('span');
  // The position moves with every poll; reading it out each time would drown out the changes that matter.
  const coordinateLine = el('p', { className: 'coordinate-line', attrs: { 'aria-live': 'off' } });

  append(
    card,
    el('header', { className: 'player-card__header' }, el('strong', { text: player.name }), chip),
    coordinateLine,
    el('div', { className: 'player-tool-row' }, el('span', { text: 'Inspect' }), inspectControls),
    el('div', { className: 'player-tool-row' }, el('span', { text: 'Speed' }), speedControls)
  );

  const update = (next: Player): void => {
    player = next;
    const online = isPlayerOnline(player);
    const disabled = !context.csrfToken || !online;
    for (const control of rowControls) {
      // A control held by a running request is released by that request, not by the poll.
      if (control.dataset.inFlight !== 'true' && control.disabled !== disabled) {
        control.disabled = disabled;
      }
    }

    const chipClass = `status-chip ${online ? 'status-chip--ok' : 'status-chip--warn'}`;
    if (chip.className !== chipClass) {
      chip.className = chipClass;
    }
    setText(chip, online ? (player.alive ? 'Online' : 'Down') : 'Offline');
    setText(coordinateLine, online ? coordinates(player) : 'No live coordinates');
  };

  update(player);
  return { element: card, update };
}

const FILTER_LABELS: Array<{ value: PlayerFilter; label: string }> = [
  { value: 'all', label: 'All' },
  { value: 'online', label: 'Online' },
  { value: 'offline', label: 'Offline' }
];

type FilterBar = {
  element: HTMLElement;
  update: (players: Player[], filter: PlayerFilter) => void;
};

function createPlayerFilters(onChange: (filter: PlayerFilter) => void): FilterBar {
  const bar = el('div', { className: 'player-filter-bar', attrs: { role: 'group', 'aria-label': 'Player status filter' } });
  const buttons = FILTER_LABELS.map((item) => {
    const button = el('button', { className: 'button button--small player-filter', attrs: { type: 'button' } });
    button.addEventListener('click', () => onChange(item.value));
    append(bar, button);
    return button;
  });

  return {
    element: bar,
    update: (players, filter) => {
      const onlineCount = players.filter(isPlayerOnline).length;
      const counts: Record<PlayerFilter, number> = {
        all: players.length,
        online: onlineCount,
        offline: players.length - onlineCount
      };
      FILTER_LABELS.forEach((item, index) => {
        const button = buttons[index] as HTMLButtonElement;
        setText(button, `${item.label} ${counts[item.value]}`);
        button.classList.toggle('player-filter--active', filter === item.value);
        button.setAttribute('aria-pressed', filter === item.value ? 'true' : 'false');
      });
    }
  };
}

// A name can appear more than once; the occurrence number keeps each repeat on its own card from poll to poll.
function playerKeys(players: Player[]): string[] {
  const seen = new Map<string, number>();
  return players.map((player) => {
    const occurrence = seen.get(player.name) ?? 0;
    seen.set(player.name, occurrence + 1);
    return `${player.name}#${occurrence}`;
  });
}

function applyPlayerFilter(players: Player[], filter: PlayerFilter): Player[] {
  if (filter === 'online') {
    return players.filter(isPlayerOnline);
  }

  if (filter === 'offline') {
    return players.filter((player) => !isPlayerOnline(player));
  }

  return players;
}

export async function renderPlayersView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('Player tools');
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  const playersRegion = el('div', { attrs: { 'aria-live': 'polite' } });
  const readOnly = el('p', { className: 'state state--readonly', text: 'Write access is not available for player actions.' });
  const emptyLine = el('p', { className: 'state state--empty' });
  const grid = el('div', { className: 'player-grid' });
  const cardSlots = createSlotList(grid);
  const cards = new Map<string, PlayerCard>();
  const gate = createUpdateGate(root);
  // Says the players on screen are no longer being refreshed; it is not the action output, which belongs to the admin's actions.
  const notice = createRefreshNotice('Players');
  const history = createPlayerHistory();
  let polls = 0;
  let timer: number | null = null;
  let currentFilter: PlayerFilter = 'all';
  let lastPlayers: Player[] | null = null;
  let refreshInFlight: Promise<void> | null = null;
  let hasRenderedPlayers = false;

  const filters = createPlayerFilters((filter) => {
    currentFilter = filter;
    if (lastPlayers) {
      showPlayers(lastPlayers);
    }
  });

  // The structure is built once and a poll only brings its parts up to date. After a failed first load the region held
  // an error line, so the structure is put back when the first players arrive.
  function showPlayers(players: Player[]): void {
    lastPlayers = players;
    if (filters.element.parentElement !== playersRegion) {
      playersRegion.replaceChildren(readOnly, filters.element, emptyLine, grid);
    }

    readOnly.hidden = Boolean(context.csrfToken);
    filters.update(players, currentFilter);
    const visible = applyPlayerFilter(players, currentFilter);
    setText(emptyLine, players.length === 0 ? 'No known players.' : visible.length === 0 ? 'No players match this filter.' : '');
    emptyLine.hidden = visible.length > 0;

    const keyed = playerKeys(visible).map((key, index) => ({ key, player: visible[index] as Player }));
    const present = new Set(keyed.map((entry) => entry.key));
    for (const key of Array.from(cards.keys())) {
      if (!present.has(key)) {
        cards.delete(key);
      }
    }

    for (const { key, player } of keyed) {
      cards.get(key)?.update(player);
    }

    cardSlots.sync(keyed.map(({ key, player }) => ({
      key,
      signature: '',
      build: () => {
        const card = createPlayerCard(player, context, output);
        cards.set(key, card);
        return card.element;
      }
    })));
    hasRenderedPlayers = true;
  }

  async function loadPlayers(): Promise<void> {
    const players = await getPlayers();
    notice.clear();
    // Held back while a press is under way in the view, then applied right after.
    gate.run(() => showPlayers(players));
  }

  async function refreshPlayers(): Promise<void> {
    if (refreshInFlight) {
      return refreshInFlight;
    }

    refreshInFlight = loadPlayers().finally(() => {
      refreshInFlight = null;
    });
    return refreshInFlight;
  }

  function handlePlayersError(error: unknown): void {
    if (!hasRenderedPlayers) {
      playersRegion.replaceChildren(errorState(error instanceof Error ? error.message : 'Players unavailable'));
      return;
    }

    // The last players read stay on screen under the line that says they are stale, until a read succeeds again.
    notice.fail(error);
  }

  function stopTimer(): void {
    if (timer !== null) {
      globalThis.clearInterval(timer);
      timer = null;
    }
  }

  function startTimer(): void {
    if (timer !== null) {
      return;
    }

    if (!root.isConnected) {
      return;
    }

    timer = window.setInterval(() => {
      if (!root.isConnected) {
        stopTimer();
        return;
      }

      // Play time moves by the minute, not with every look at who is where.
      polls += 1;
      if (polls % HISTORY_EVERY_POLLS === 0) {
        void history.refresh();
      }
      void refreshPlayers().catch((error: unknown) => {
        handlePlayersError(error);
      });
    }, PLAYERS_REFRESH_MS);
  }

  root.addEventListener('wrsm:view-pause', stopTimer);
  root.addEventListener('wrsm:view-activate', startTimer);
  // Also sent when another server was selected, whose history is a different one.
  root.addEventListener('wrsm:view-refresh', () => {
    void history.refresh();
  });
  root.addEventListener('wrsm:view-resume', () => {
    startTimer();
    void history.refresh();
    void refreshPlayers().catch((error: unknown) => {
      handlePlayersError(error);
    });
  });

  append(
    playersRegion,
    readOnlyNotice(context.csrfToken, 'Write access is not available for player actions.'),
    emptyState('Loading players...')
  );
  append(root, notice.element, playersRegion, output, history.element);
  void history.refresh();
  void refreshPlayers()
    .catch((error: unknown) => {
      handlePlayersError(error);
    })
    .finally(startTimer);

  return root;
}

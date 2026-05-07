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

const PLAYERS_REFRESH_MS = 5000;

type PlayerFilter = 'all' | 'online' | 'offline';

function coordinates(player: Player): string {
  return formatCoordinates(player);
}

function isPlayerOnline(player: Player): boolean {
  return player.online !== false;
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

function playerCard(player: Player, context: ViewContext, output: HTMLElement): HTMLElement {
  const card = el('article', { className: 'player-card', attrs: { 'data-player-name': player.name } });
  const online = isPlayerOnline(player);
  const disabled = !context.csrfToken || !online;
  const inspectKind = el('select', { attrs: { 'aria-label': `Inspect ${player.name}` } });
  for (const kind of ['position', 'health', 'stamina', 'info'] satisfies PlayerInspectKind[]) {
    append(inspectKind, el('option', { text: kind, attrs: { value: kind } }));
  }
  inspectKind.disabled = disabled;

  const inspectButton = el('button', { className: 'button button--small', text: 'Inspect' });
  inspectButton.type = 'button';
  inspectButton.disabled = disabled;

  const speed = el('input', { attrs: { 'aria-label': `Speed multiplier for ${player.name}` } });
  speed.type = 'number';
  speed.min = '0.1';
  speed.max = '10';
  speed.step = '0.1';
  speed.value = '1';
  speed.disabled = disabled;

  const speedButton = el('button', { className: 'button button--small', text: 'Set speed' });
  speedButton.type = 'button';
  speedButton.disabled = disabled;
  const rowControls = [inspectButton, speedButton, speed, inspectKind];
  inspectButton.addEventListener('click', inFlightGuard(rowControls, async () => {
    if (!context.csrfToken) {
      return;
    }
    if (!online) {
      output.textContent = `${player.name} is offline.`;
      return;
    }
    await runPlayerAction(
      () => inspectPlayer(player.name, inspectKind.value as PlayerInspectKind, context.csrfToken as string),
      output
    );
  }));
  speedButton.addEventListener('click', inFlightGuard(rowControls, async () => {
    if (!context.csrfToken) {
      return;
    }
    if (!online) {
      output.textContent = `${player.name} is offline.`;
      return;
    }
    const multiplier = Math.min(10, Math.max(0.1, Number(speed.value) || 1));
    speed.value = String(multiplier);
    await runPlayerAction(() => setPlayerSpeed(player.name, multiplier, context.csrfToken as string), output);
  }));

  const inspectControls = el('div', { className: 'inline-controls' }, inspectKind, inspectButton);
  const speedControls = el('div', { className: 'inline-controls' }, speed, speedButton);

  append(
    card,
    el(
      'header',
      { className: 'player-card__header' },
      el('strong', { text: player.name }),
      el('span', {
        className: `status-chip ${online ? 'status-chip--ok' : 'status-chip--warn'}`,
        text: online ? (player.alive ? 'Online' : 'Down') : 'Offline'
      })
    ),
    el('p', { className: 'coordinate-line', text: online ? coordinates(player) : 'No live coordinates' }),
    el('div', { className: 'player-tool-row' }, el('span', { text: 'Inspect' }), inspectControls),
    el('div', { className: 'player-tool-row' }, el('span', { text: 'Speed' }), speedControls)
  );
  return card;
}

function renderPlayerFilters(players: Player[], filter: PlayerFilter, onChange: (filter: PlayerFilter) => void): HTMLElement {
  const onlineCount = players.filter(isPlayerOnline).length;
  const offlineCount = players.length - onlineCount;
  const filters: Array<{ value: PlayerFilter; label: string; count: number }> = [
    { value: 'all', label: 'All', count: players.length },
    { value: 'online', label: 'Online', count: onlineCount },
    { value: 'offline', label: 'Offline', count: offlineCount }
  ];

  const bar = el('div', { className: 'player-filter-bar', attrs: { role: 'group', 'aria-label': 'Player status filter' } });
  for (const item of filters) {
    const button = el('button', {
      className: `button button--small player-filter${filter === item.value ? ' player-filter--active' : ''}`,
      text: `${item.label} ${item.count}`,
      attrs: { type: 'button', 'aria-pressed': filter === item.value ? 'true' : 'false' }
    });
    button.addEventListener('click', () => onChange(item.value));
    append(bar, button);
  }

  return bar;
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

function renderPlayers(players: Player[], filter: PlayerFilter, context: ViewContext, output: HTMLElement): HTMLElement {
  if (players.length === 0) {
    return emptyState('No known players.');
  }

  const filtered = applyPlayerFilter(players, filter);
  if (filtered.length === 0) {
    return emptyState('No players match this filter.');
  }

  return el('div', { className: 'player-grid' }, ...filtered.map((player) => playerCard(player, context, output)));
}

export async function renderPlayersView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('Player tools');
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  const playersRegion = el('div', { attrs: { 'aria-live': 'polite' } });
  let timer: number | null = null;
  let currentFilter: PlayerFilter = 'all';
  let refreshInFlight: Promise<void> | null = null;
  let hasRenderedPlayers = false;

  async function loadPlayers(): Promise<void> {
    const players = await getPlayers();
    const renderCurrent = (nextFilter: PlayerFilter): void => {
      currentFilter = nextFilter;
      playersRegion.replaceChildren();
      append(
        playersRegion,
        readOnlyNotice(context.csrfToken, 'Write access is not available for player actions.'),
        renderPlayerFilters(players, currentFilter, renderCurrent),
        renderPlayers(players, currentFilter, context, output)
      );
    };
    hasRenderedPlayers = true;

    playersRegion.replaceChildren();
    append(
      playersRegion,
      readOnlyNotice(context.csrfToken, 'Write access is not available for player actions.'),
      renderPlayerFilters(players, currentFilter, renderCurrent),
      renderPlayers(players, currentFilter, context, output)
    );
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
    const message = error instanceof Error ? error.message : 'Players unavailable';
    if (!hasRenderedPlayers) {
      playersRegion.replaceChildren(errorState(message));
      return;
    }

    output.textContent = message;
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

      void refreshPlayers().catch((error: unknown) => {
        handlePlayersError(error);
      });
    }, PLAYERS_REFRESH_MS);
  }

  root.addEventListener('wrsm:view-pause', stopTimer);
  root.addEventListener('wrsm:view-activate', startTimer);
  root.addEventListener('wrsm:view-resume', () => {
    startTimer();
    void refreshPlayers().catch((error: unknown) => {
      handlePlayersError(error);
    });
  });

  append(
    playersRegion,
    readOnlyNotice(context.csrfToken, 'Write access is not available for player actions.'),
    emptyState('Loading players...')
  );
  append(root, playersRegion, output);
  void refreshPlayers()
    .catch((error: unknown) => {
      handlePlayersError(error);
    })
    .finally(startTimer);

  return root;
}

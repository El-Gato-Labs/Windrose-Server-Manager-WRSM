import { checkForUpdates, type UpdateComponent, type UpdateStatus } from '../api';
import { el, inFlightGuard, type ViewContext } from '../dom';
import { formatDateTime } from '../time';
import { errorMessage } from './viewSupport';

export type UpdatePanel = {
  element: HTMLElement;
  // Call before reading the status: what was read while a requested check ran or ended is older than its result.
  beginRead: () => number;
  // Null when the status could not be read.
  show: (status: UpdateStatus | null, read: number, timeZoneId?: string | null) => void;
};

function describe(component: UpdateComponent): string {
  const installed = component.installed ?? 'Unknown';
  if (component.updateAvailable) {
    return `${installed}, ${component.latest} available`;
  }

  return component.installed && component.latest && !component.error ? `${installed}, up to date` : installed;
}

function badge(label: string): { element: HTMLElement; show: (component: UpdateComponent | null) => void } {
  const value = el('strong');
  const element = el('div', {}, el('span', { text: label }), value);
  return {
    element,
    show: (component) => {
      const text = component ? describe(component) : 'Unknown';
      if (value.textContent !== text) {
        value.textContent = text;
      }
      element.className = `metric-badge metric-badge--${component?.updateAvailable ? 'warn' : 'neutral'}`;
    }
  };
}

// Kept apart from the dashboard's own action lock: a check can take a minute, and nothing else has to wait for it.
export function createUpdatePanel(context: ViewContext): UpdatePanel {
  const game = badge('Game build');
  const windrosePlus = badge('WindrosePlus version');
  const check = el('button', { className: 'button button--small', text: 'Check for updates', attrs: { type: 'button', 'data-focus-key': 'check-updates' } });
  const checkedAt = el('span', { className: 'meta' });
  const failure = el('p', { className: 'update-panel__failure', attrs: { role: 'status' } });
  const element = el(
    'section',
    { className: 'status-strip update-panel', attrs: { 'aria-label': 'Updates' } },
    game.element,
    windrosePlus.element,
    el('div', { className: 'update-panel__check' }, check, checkedAt),
    failure
  );
  let current: UpdateStatus | null = null;
  let timeZone: string | null | undefined;
  let requestError = '';
  let requesting = false;
  let checks = 0;

  function paint(): void {
    game.show(current?.game ?? null);
    windrosePlus.show(current?.windrosePlus ?? null);
    const busy = requesting || current?.checking === true;
    check.disabled = !context.csrfToken || busy;
    checkedAt.textContent = busy ? 'Checking...' : current?.checkedAt ? formatDateTime(current.checkedAt, timeZone) : '';
    const message = [requestError, current?.game.error, current?.windrosePlus.error].filter(Boolean).join(' ');
    if (failure.textContent !== message) {
      failure.textContent = message;
    }
    failure.hidden = !message;
  }

  check.addEventListener('click', inFlightGuard([check], async () => {
    requesting = true;
    requestError = '';
    paint();
    try {
      current = await checkForUpdates(context.csrfToken as string);
    } finally {
      requesting = false;
      checks += 1;
    }
  }, (error) => {
    requestError = errorMessage(error, 'Update check failed');
  }, paint));
  paint();

  return {
    element,
    beginRead: () => checks,
    show: (status, read, timeZoneId) => {
      timeZone = timeZoneId;
      if (status && !requesting && read === checks) {
        current = status;
      }
      paint();
    }
  };
}

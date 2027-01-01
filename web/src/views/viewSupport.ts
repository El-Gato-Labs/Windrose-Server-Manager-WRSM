import { getServerState, type Capability, type ServerOperationKind } from '../api';
import { append, el } from '../dom';

export const ANNOUNCE_CAPABILITY = 'players.announce';

/**
 * Why players cannot be warned in game, or null when they can. Only an explicit "unavailable" from the server blocks:
 * a capability list that does not mention the capability is no evidence either way.
 */
export function inGameWarningBlocker(capabilities: Capability[] | null | undefined): string | null {
  const capability = capabilities?.find((candidate) => candidate.name === ANNOUNCE_CAPABILITY);
  if (!capability || capability.available) {
    return null;
  }

  return capability.reason || 'Players cannot be warned in game.';
}

export function errorMessage(error: unknown, fallback: string): string {
  return error instanceof Error && error.message ? error.message : fallback;
}

/** Writes a failure into a view's action output and makes sure that output is visible. */
export function showError(output: HTMLElement, error: unknown, fallback: string): void {
  output.textContent = errorMessage(error, fallback);
  output.hidden = false;
}

/** Writes a message into a view's action output; a failure is announced as an alert and styled as one. */
export function showOutcome(output: HTMLElement, message: string, failed = false): void {
  output.textContent = message;
  output.hidden = false;
  output.setAttribute('role', failed ? 'alert' : 'status');
  output.classList.toggle('action-output--error', failed);
}

/**
 * Writes a failure followed by one recovery action (for example Reload). The action lives in the output line itself,
 * so the next message written there removes it.
 */
export function showFailureWithAction(
  output: HTMLElement,
  message: string,
  actionLabel: string,
  onAction: () => void
): void {
  showOutcome(output, message, true);
  const action = el('button', { className: 'button button--small action-output__action', text: actionLabel });
  action.type = 'button';
  action.addEventListener('click', onAction);
  append(output, action);
}

export type RefreshNotice = {
  element: HTMLElement;
  /** True while the latest refresh failed. */
  isFailing: () => boolean;
  fail: (error: unknown) => void;
  clear: () => void;
};

/**
 * The line a polling view keeps on screen while its refreshes fail. The last good data stays visible, so the line is
 * what stops it from passing as current; it stays until a refresh succeeds. `subject` is the thing being read.
 */
export function createRefreshNotice(subject: string): RefreshNotice {
  const element = el('p', { className: 'state state--error refresh-notice', attrs: { role: 'alert' } });
  element.hidden = true;
  let failing = false;

  return {
    element,
    isFailing: () => failing,
    fail: (error) => {
      failing = true;
      // Written only when it changes: a poll that fails the same way every few seconds must not re-announce itself.
      const text = `${subject} unavailable: ${errorMessage(error, 'request failed')}`;
      if (element.textContent !== text) {
        element.textContent = text;
      }
      element.hidden = false;
    },
    clear: () => {
      failing = false;
      element.hidden = true;
      element.textContent = '';
    }
  };
}

export type ApiFailure = {
  status: number;
  detail: string;
};

/** The server refused a config save because the file changed on disk after the editor loaded it. */
export function isStaleFileConflict(failure: ApiFailure | null): boolean {
  return failure !== null && failure.status === 409 && /\bchanged since you opened it\b/i.test(failure.detail);
}

/** The request flags a refused write can be resent with once the admin has agreed to the risk. */
export type RetryFlag = 'allowIncomplete' | 'allowOtherInstall' | 'force';

// Each refusal ends with one fixed sentence that names its own flag. Only that closing sentence is read: an install
// path or a server name earlier in the message ("...\force\...", "Task Force") must never read as an override.
const RETRY_HINTS: ReadonlyArray<{ flag: RetryFlag; pattern: RegExp }> = [
  { flag: 'allowOtherInstall', pattern: /\ballowOtherInstall\b/i },
  { flag: 'allowIncomplete', pattern: /\ballowIncomplete\b/i },
  { flag: 'force', pattern: /\b(?:set force|resend with force)\b/i }
];

function closingSentence(detail: string): { start: number; text: string } {
  const trimmed = detail.trimEnd();
  const body = trimmed.replace(/[.!?]+$/, '');
  const boundary = Math.max(body.lastIndexOf('. '), body.lastIndexOf('! '), body.lastIndexOf('? '));
  const start = boundary === -1 ? 0 : boundary + 2;
  return { start, text: trimmed.slice(start) };
}

/** Which flag the closing sentence of a refusal asks the caller to resend with; null when it offers no override. */
export function retryFlag(detail: string): RetryFlag | null {
  const { text } = closingSentence(detail);
  return RETRY_HINTS.find((hint) => hint.pattern.test(text))?.flag ?? null;
}

/**
 * The server's closing sentence names the request flag ("Resend with force to save anyway.", "Set force to restore it
 * anyway."); the confirm dialog asks the question instead, so the sentence is dropped from the explanation.
 */
export function withoutRetryHint(detail: string): string {
  if (retryFlag(detail) === null) {
    return detail;
  }

  return detail.slice(0, closingSentence(detail).start).trim() || detail;
}

const OPERATION_KIND_LABELS: Record<string, string> = {
  Start: 'Starting',
  Stop: 'Stopping',
  Restart: 'Restarting',
  RestartWithUpdate: 'Updating and restarting',
  UpdateWhileStopped: 'Updating',
  Restore: 'Restoring backup',
  ConfigChange: 'Saving configuration'
};

// The API serializes enums by name; the ordinals only matter if that ever changes, and follow the server's declaration order.
const OPERATION_KIND_ORDINALS = [
  'None',
  'Start',
  'Stop',
  'Restart',
  'RestartWithUpdate',
  'UpdateWhileStopped',
  'Restore',
  'ConfigChange'
];

/** Readable name of what a server operation is doing, for the dashboard and anywhere else the kind is shown. */
export function operationKindLabel(kind: ServerOperationKind | null | undefined): string {
  if (kind === null || kind === undefined) {
    return 'Unknown';
  }

  const name = typeof kind === 'number' ? OPERATION_KIND_ORDINALS[kind] ?? String(kind) : kind;
  return OPERATION_KIND_LABELS[name] ?? name;
}

/**
 * Reads the HTTP status and server-provided error text from an ApiError. Duck-typed so views do not need a runtime
 * import of the class from the api module.
 */
export function readApiFailure(error: unknown): ApiFailure | null {
  if (!(error instanceof Error) || error.name !== 'ApiError') {
    return null;
  }

  const candidate = error as Error & { status?: unknown; detail?: unknown };
  if (typeof candidate.status !== 'number') {
    return null;
  }

  return {
    status: candidate.status,
    detail: typeof candidate.detail === 'string' && candidate.detail ? candidate.detail : error.message
  };
}

export type GameGate = {
  // True while the game must not be changed (running, starting, stopping) or its state could not be read.
  locked: boolean;
  // One short operational line explaining the lock; null when nothing is blocking.
  message: string | null;
};

export const PENDING_GAME_GATE: GameGate = { locked: true, message: null };

/**
 * Reads the live game state for views whose writes the server refuses while the game is up. The server stays
 * authoritative; this only keeps the controls from offering an action that is certain to be rejected.
 * An unreadable state locks the controls rather than pretending the server is stopped.
 */
export async function readGameGate(subject: string): Promise<GameGate> {
  try {
    const state = await getServerState();
    switch (String(state.game.state).toLowerCase()) {
      case 'running':
        return { locked: true, message: `Server is running. Stop it to ${subject}.` };
      case 'starting':
        return { locked: true, message: `Server is starting. Stop it to ${subject}.` };
      case 'stopping':
        return { locked: true, message: `Server is stopping. Wait for it to stop to ${subject}.` };
      case 'unknown':
        // The server refuses these writes when it cannot tell whether the game is down, so offering them would only fail.
        return { locked: true, message: `Server state could not be confirmed. Confirm the server is stopped to ${subject}.` };
      default:
        return { locked: false, message: null };
    }
  } catch (error) {
    return { locked: true, message: `Server state unavailable: ${errorMessage(error, 'request failed')}` };
  }
}

export function formatBytes(value: number): string {
  if (!Number.isFinite(value) || value < 0) {
    return '0 B';
  }

  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let size = value;
  let unit = 0;
  while (size >= 1024 && unit < units.length - 1) {
    size /= 1024;
    unit += 1;
  }

  return `${unit === 0 ? size.toFixed(0) : size.toFixed(1)} ${units[unit]}`;
}

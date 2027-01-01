export type ConsoleSource = 'game' | 'events';

export type ConsoleStreamState = 'connecting' | 'connected' | 'reconnecting' | 'unavailable';

export type ConsoleStreamHandlers = {
  /** Fires when the stream opens. `reconnect` is true when this connection follows an earlier one. */
  onOpen: (reconnect: boolean) => void;
  onLine: (text: string) => void;
  onStatus: (text: string) => void;
  onState: (state: ConsoleStreamState, detail?: string) => void;
};

export type ConsoleStreamConnection = {
  close: () => void;
};

const STREAM_PATH = '/api/v1/console/stream';
const RETRY_MIN_MS = 5_000;
const RETRY_MAX_MS = 60_000;
// EventSource.CLOSED: the browser gave up (for example on a 401 or 409 response) and will not reconnect.
const EVENT_SOURCE_CLOSED = 2;

export function consoleStreamUrl(source: ConsoleSource): string {
  return `${STREAM_PATH}?source=${encodeURIComponent(source)}`;
}

/**
 * Opens the live console stream. While the browser is reconnecting on its own the state is reported as
 * `reconnecting`; when it gives up on a failed response, the stream is re-opened with a growing delay and the
 * reason the server refused it is reported as the `unavailable` detail.
 */
export function openConsoleStream(source: ConsoleSource, handlers: ConsoleStreamHandlers): ConsoleStreamConnection {
  const url = consoleStreamUrl(source);
  let closed = false;
  let hasOpened = false;
  let eventSource: EventSource | null = null;
  let retryTimer: number | null = null;
  let retryDelay = RETRY_MIN_MS;
  let probe: AbortController | null = null;

  function readText(event: Event): string | null {
    try {
      const parsed = JSON.parse((event as MessageEvent<string>).data) as { text?: unknown };
      return typeof parsed.text === 'string' ? parsed.text : null;
    } catch {
      return null;
    }
  }

  function deliver(event: Event, handler: (text: string) => void): void {
    if (closed) {
      return;
    }

    const text = readText(event);
    if (text === null) {
      handlers.onStatus('Received an unreadable console event.');
      return;
    }

    handler(text);
  }

  async function describeFailure(): Promise<string> {
    if (typeof fetch !== 'function') {
      return 'Console stream is not reachable.';
    }

    const controller = new AbortController();
    probe = controller;
    try {
      const response = await fetch(url, { signal: controller.signal, credentials: 'same-origin' });
      if (response.status === 401) {
        return 'Sign in again to view the console.';
      }

      if (!response.ok) {
        const body = (await response.json().catch(() => null)) as { error?: unknown } | null;
        return typeof body?.error === 'string' && body.error.length > 0
          ? body.error
          : `Console stream returned HTTP ${response.status}.`;
      }

      return 'Console stream connection failed.';
    } catch {
      return 'Console stream is not reachable.';
    } finally {
      controller.abort();
      if (probe === controller) {
        probe = null;
      }
    }
  }

  function scheduleRetry(): void {
    if (closed || retryTimer !== null) {
      return;
    }

    retryTimer = window.setTimeout(() => {
      retryTimer = null;
      connect();
    }, retryDelay);
    retryDelay = Math.min(retryDelay * 2, RETRY_MAX_MS);
  }

  function handleFailure(stream: EventSource): void {
    stream.close();
    if (eventSource === stream) {
      eventSource = null;
    }

    handlers.onState('unavailable');
    void describeFailure().then((detail) => {
      if (!closed && eventSource === null) {
        handlers.onState('unavailable', detail);
      }
    });
    scheduleRetry();
  }

  function connect(): void {
    if (closed) {
      return;
    }

    if (typeof EventSource === 'undefined') {
      handlers.onState('unavailable', 'This browser cannot stream the console.');
      return;
    }

    handlers.onState(hasOpened ? 'reconnecting' : 'connecting');
    const stream = new EventSource(url);
    eventSource = stream;

    stream.onopen = () => {
      if (closed || eventSource !== stream) {
        return;
      }

      const reconnect = hasOpened;
      hasOpened = true;
      retryDelay = RETRY_MIN_MS;
      handlers.onOpen(reconnect);
      handlers.onState('connected');
    };
    stream.onerror = () => {
      if (closed || eventSource !== stream) {
        return;
      }

      if (stream.readyState === EVENT_SOURCE_CLOSED) {
        handleFailure(stream);
        return;
      }

      handlers.onState('reconnecting');
    };
    stream.addEventListener('line', (event) => deliver(event, handlers.onLine));
    stream.addEventListener('status', (event) => deliver(event, handlers.onStatus));
  }

  connect();

  return {
    close: () => {
      closed = true;
      if (retryTimer !== null) {
        window.clearTimeout(retryTimer);
        retryTimer = null;
      }

      probe?.abort();
      probe = null;
      eventSource?.close();
      eventSource = null;
    }
  };
}

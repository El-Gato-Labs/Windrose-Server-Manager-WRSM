import type { ServerState } from './api';

export type Child = Node | string | number | boolean | null | undefined;

type ElementOptions = {
  className?: string;
  text?: string;
  attrs?: Record<string, string | number | boolean | null | undefined>;
};

export type ServerChangedOptions = {
  // The view that reports the change. It stays cached and refreshes in place, so its own result line survives, while
  // every other cached view is discarded. It does not have to be the view on screen.
  keep?: HTMLElement;
  // The active server the caller already knows about, so the same switch is not announced again when it is next seen.
  activeServerId?: string | null;
};

export type ViewContext = {
  csrfToken: string | null;
  // Reloads `view` (the caller's own root) in place. Without one, the view on screen is refreshed, which is only right
  // for a caller that has no root of its own: a background action must not reload whatever the admin is looking at.
  refresh: (view?: HTMLElement) => void;
  navigate?: (view: string, focusId?: string) => void;
  setActiveServerName?: (name: string | null) => void;
  // The active server of an inventory that was just read. When it is not the one the app last saw (another tab or the
  // server itself switched it), cached views are dropped; `keep` is the reporting view, as for serverChanged.
  observeActiveServer?: (activeServerId: string | null, options?: Pick<ServerChangedOptions, 'keep'>) => void;
  // The selected server, or the data on disk behind it, changed: drop every cached view so none keeps old data.
  serverChanged?: (options?: ServerChangedOptions) => void;
  // Counts selections of another server (and changes to the data behind it). A question put to the admin is void when
  // it moved while the question was open.
  serverEpoch?: () => number;
  // The active server the app last saw (null: none; undefined: not read yet). Lifecycle requests name it so the
  // server can refuse them if another server is active by the time they arrive.
  activeServerId?: () => string | null | undefined;
  // A view that has just read the state of the game hands it on, so the state beside the page titles is as fresh. It
  // names the serverEpoch its read began in: what it learned about a server that is no longer selected is ignored.
  reportServerState?: (state: ServerState, epoch: number | undefined) => void;
};

type DisableableControl = HTMLButtonElement | HTMLInputElement | HTMLSelectElement;

export function el<K extends keyof HTMLElementTagNameMap>(
  tagName: K,
  options: ElementOptions = {},
  ...children: Child[]
): HTMLElementTagNameMap[K] {
  const element = document.createElement(tagName);

  if (options.className) {
    element.className = options.className;
  }

  if (options.text !== undefined) {
    element.textContent = options.text;
  }

  if (options.attrs) {
    for (const [name, value] of Object.entries(options.attrs)) {
      if (value === null || value === undefined || value === false) {
        continue;
      }

      element.setAttribute(name, value === true ? '' : String(value));
    }
  }

  append(element, ...children);
  return element;
}

export function append(parent: Node, ...children: Child[]): void {
  for (const child of children) {
    if (child === null || child === undefined || child === false) {
      continue;
    }

    parent.appendChild(child instanceof Node ? child : document.createTextNode(String(child)));
  }
}

export function icon(name: string): HTMLElement {
  return el('i', { attrs: { 'data-lucide': name, 'aria-hidden': 'true' } });
}

export function emptyState(message: string): HTMLElement {
  return el('p', { className: 'state state--empty', text: message });
}

export function errorState(message: string): HTMLElement {
  return el('p', { className: 'state state--error', text: message, attrs: { role: 'alert' } });
}

// The page title above the view (the shell's h1) already names it, so the section is only labelled for assistive technology.
export function workspace(title: string): HTMLElement {
  return el('section', { className: 'workspace', attrs: { 'aria-label': title } });
}

/** Marks an element of a view that holds edits the admin has not saved; the shell warns before the page is left. */
export function setDirty(target: HTMLElement, dirty: boolean): void {
  if (dirty) {
    target.dataset.dirty = 'true';
  } else {
    delete target.dataset.dirty;
  }
}

/** True while `view` or anything inside it holds unsaved edits. */
export function hasUnsavedEdits(view: HTMLElement): boolean {
  return view.dataset.dirty === 'true' || view.querySelector('[data-dirty="true"]') !== null;
}

/**
 * Whether a `wrsm:view-refresh` may rebuild `view` from the server. A refresh the view asked for itself (its own save
 * or action, through `context.refresh(view)`) always may; one it did not cause must not throw away unsaved edits.
 */
export function mayRebuildOnRefresh(event: Event, view: HTMLElement): boolean {
  const detail = (event as CustomEvent<{ caused?: boolean } | null>).detail;
  return detail?.caused === true || !hasUnsavedEdits(view);
}

export function readOnlyNotice(csrfToken: string | null, message: string): HTMLElement | null {
  return csrfToken ? null : el('p', { className: 'state state--readonly', text: message });
}

export function tableScroll(table: HTMLTableElement): HTMLElement {
  return el('div', { className: 'table-scroll' }, table);
}

/**
 * Runs `action` once at a time with `controls` disabled while it is pending. When `onError` is given, a rejected
 * action is reported through it so the failure reaches the user instead of becoming an unhandled rejection.
 *
 * The disabled state the controls had at click time is restored afterwards, which is only right while nothing else
 * locks them during the request. A view with its own locks (a game gate, a stale session) passes `onSettled` and
 * re-applies its current state there instead; the click-time snapshot is then not used.
 *
 * While a request is out its controls carry `data-in-flight`, which tells the shell not to discard the view (and the
 * result line the request will write into) when the selected server changes.
 */
export function inFlightGuard(
  controls: DisableableControl[],
  action: () => Promise<void>,
  onError?: (error: unknown) => void,
  onSettled?: () => void
): () => void {
  let inFlight = false;
  return () => {
    if (inFlight) {
      return;
    }

    inFlight = true;
    const previous = controls.map((control) => control.disabled);
    controls.forEach((control) => {
      control.disabled = true;
      control.dataset.inFlight = 'true';
    });

    let pending: Promise<void>;
    try {
      pending = action();
    } catch (error) {
      pending = Promise.reject(error);
    }

    const handled = onError
      ? pending.catch((error: unknown) => {
        try {
          onError(error);
        } catch (reportingError) {
          console.error(reportingError);
        }
      })
      : pending;

    void handled.finally(() => {
      inFlight = false;
      controls.forEach((control) => {
        delete control.dataset.inFlight;
      });
      if (!onSettled) {
        controls.forEach((control, index) => {
          control.disabled = previous[index] ?? false;
        });
        return;
      }

      try {
        onSettled();
      } catch (settleError) {
        console.error(settleError);
      }
    });
  };
}

export type ExclusiveRunner = {
  isBusy: () => boolean;
  /** Wraps `action` as an event handler that does nothing while another guarded action of the view is in flight. */
  guard: (action: () => Promise<void>, onError?: (error: unknown) => void) => () => void;
};

/**
 * One in-flight slot for a whole view. Unlike per-control guards it survives the view rebuilding its controls, so
 * `isBusy` can be applied to the rebuilt ones. While busy the view root carries `data-busy`, which tells the shell not
 * to discard the view (and the result line its pending request will write into) when the selected server changes.
 *
 * The control that was clicked is disabled while the request runs and so drops keyboard focus; once the request
 * settles, focus goes back to the control with the same `data-focus-key` unless the admin has moved it elsewhere.
 */
export function createExclusiveRunner(owner: HTMLElement, onChange: () => void): ExclusiveRunner {
  let busy = false;

  function setBusy(next: boolean): void {
    busy = next;
    if (next) {
      owner.dataset.busy = 'true';
    } else {
      delete owner.dataset.busy;
    }

    onChange();
  }

  return {
    isBusy: () => busy,
    guard: (action, onError) => () => {
      if (busy) {
        return;
      }

      const focus = captureFocus(owner);
      setBusy(true);
      let pending: Promise<void>;
      try {
        pending = action();
      } catch (error) {
        pending = Promise.reject(error);
      }

      void pending
        .catch((error: unknown) => {
          if (!onError) {
            console.error(error);
            return;
          }

          try {
            onError(error);
          } catch (reportingError) {
            console.error(reportingError);
          }
        })
        .finally(() => {
          setBusy(false);
          if (focus && (document.activeElement === null || document.activeElement === document.body)) {
            restoreFocus(owner, focus);
          }
        });
    }
  };
}

export type FocusSnapshot = {
  key: string;
  selection: { start: number; end: number; direction: 'forward' | 'backward' | 'none' } | null;
};

/** Remembers which keyed control inside `root` has focus (and its caret) so a rebuild of `root` can hand it back. */
export function captureFocus(root: HTMLElement): FocusSnapshot | null {
  const focused = document.activeElement;
  if (!(focused instanceof HTMLElement) || !root.contains(focused) || !focused.dataset.focusKey) {
    return null;
  }

  let selection: FocusSnapshot['selection'] = null;
  if (focused instanceof HTMLInputElement || focused instanceof HTMLTextAreaElement) {
    try {
      if (focused.selectionStart !== null && focused.selectionEnd !== null) {
        selection = {
          start: focused.selectionStart,
          end: focused.selectionEnd,
          direction: focused.selectionDirection ?? 'none'
        };
      }
    } catch {
      // Input types without a selection (number, checkbox) throw or report null.
    }
  }

  return { key: focused.dataset.focusKey, selection };
}

/** Focuses the rebuilt control that has the captured key; a control that is now disabled cannot take focus and is skipped. */
export function restoreFocus(root: HTMLElement, snapshot: FocusSnapshot | null): void {
  if (!snapshot) {
    return;
  }

  const target = Array
    .from(root.querySelectorAll<HTMLElement>('[data-focus-key]'))
    .find((candidate) => candidate.dataset.focusKey === snapshot.key);
  if (!target) {
    return;
  }

  // Focus is handed back to where it already was, so the page must not scroll to it (the dashboard does this every poll).
  target.focus({ preventScroll: true });
  if (snapshot.selection && (target instanceof HTMLInputElement || target instanceof HTMLTextAreaElement)) {
    try {
      target.setSelectionRange(snapshot.selection.start, snapshot.selection.end, snapshot.selection.direction);
    } catch {
      // Input types without a selection do not take a range.
    }
  }
}

/** Rebuilds `root` through `rebuild` without losing keyboard focus: every control that should keep it carries `data-focus-key`. */
export function rebuildKeepingFocus(root: HTMLElement, rebuild: () => void): void {
  const snapshot = captureFocus(root);
  rebuild();
  restoreFocus(root, snapshot);
}

/** Saves something already in memory as a file. */
export function saveBlob(content: Blob, fileName: string): void {
  const url = URL.createObjectURL(content);
  const link = document.createElement('a');
  link.href = url;
  link.download = fileName;
  link.hidden = true;
  document.body.append(link);
  link.click();
  link.remove();
  // The browser reads the address after the click returns.
  window.setTimeout(() => URL.revokeObjectURL(url), 10_000);
}

/** Starts the browser's own download of `url` (a same-origin link), which streams to disk and shows its progress. */
export function startDownload(url: string): void {
  const link = document.createElement('a');
  link.href = url;
  link.download = '';
  link.hidden = true;
  document.body.append(link);
  link.click();
  link.remove();
}

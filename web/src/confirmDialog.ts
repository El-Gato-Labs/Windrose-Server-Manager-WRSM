import { el } from './dom';

export type ConfirmOptions = {
  /** The question. Set as text, so it may carry server-provided detail. Line breaks are kept. */
  message: string;
  /** The action the confirm button performs ("Stop server", "Delete backup"); never a bare "OK". */
  confirmLabel: string;
  /** Marks the confirm button as destructive. Focus then starts on Cancel unless `initialFocus` says otherwise. */
  destructive?: boolean;
  /** Which button takes focus when the dialog opens. Defaults to Cancel for destructive actions, else the confirm button. */
  initialFocus?: 'confirm' | 'cancel';
  /**
   * The view the question belongs to. When it leaves the page while the dialog is open (the selected server changed
   * and the view was discarded), the dialog closes unconfirmed: the answer would apply to something else.
   */
  owner?: HTMLElement;
  /**
   * Which server the question is about. An answer given after the selection changed would act on a different server:
   * confirmAction then throws ServerChangedError instead of resolving, whatever the answer was. The request that
   * follows a confirmation also names the server (`serverGuard.serverId`), so the server refuses it as well.
   */
  serverGuard?: ServerGuard;
};

export type ServerGuard = {
  current: () => number;
  start: number;
  /** The active server id at the moment of capture, when the shell knows it; sent with the confirmed request. */
  serverId?: string;
};

/**
 * Reads the shell's server epoch and active server id now; undefined when the view has no shell (nothing can change
 * under it). The id is what the confirmed request names, so the server refuses it if another server is active by then.
 */
export function captureServerGuard(context: {
  serverEpoch?: () => number;
  activeServerId?: () => string | null | undefined;
}): ServerGuard | undefined {
  if (!context.serverEpoch) {
    return undefined;
  }

  const serverId = context.activeServerId?.();
  return {
    current: context.serverEpoch,
    start: context.serverEpoch(),
    ...(serverId ? { serverId } : {})
  };
}

export class ServerChangedError extends Error {
  constructor() {
    super('The active server changed; nothing was done.');
    this.name = 'ServerChangedError';
  }
}

export const CONFIRM_CLOSED_EVENT = 'wrsm:confirm-closed';

type OpenDialog = {
  dialog: HTMLDialogElement;
  settle: (confirmed: boolean) => void;
};

let active: OpenDialog | null = null;
let nextId = 0;

/** True while a confirmation is on screen; views hold back DOM updates until it closes. */
export function isConfirmDialogOpen(): boolean {
  return active !== null;
}

/** Closes the open confirmation, if any, as declined. */
export function dismissConfirmDialog(): void {
  active?.settle(false);
}

function focusKeyOf(element: Element | null): string | null {
  return element instanceof HTMLElement ? element.dataset.focusKey ?? null : null;
}

/**
 * Asks the admin to confirm an action in the page itself. `window.confirm` is not usable here: embedded browsers
 * cancel it without showing anything, so the action silently never runs.
 *
 * Resolves true only for the confirm button. Escape, Cancel and any other way of closing resolve false. Only one
 * confirmation is open at a time; asking again while one is open resolves false without showing a second dialog.
 */
export async function confirmAction(options: ConfirmOptions): Promise<boolean> {
  const guard = options.serverGuard;
  if (guard && guard.current() !== guard.start) {
    throw new ServerChangedError();
  }

  const confirmed = await openDialog(options);
  if (guard && guard.current() !== guard.start) {
    throw new ServerChangedError();
  }

  return confirmed;
}

function openDialog(options: ConfirmOptions): Promise<boolean> {
  // A dialog that left the page without closing (its element was removed) holds every later question; release it.
  if (active && !active.dialog.isConnected) {
    active.settle(false);
  }

  if (active) {
    return Promise.resolve(false);
  }

  const invoker = document.activeElement instanceof HTMLElement ? document.activeElement : null;
  const invokerKey = focusKeyOf(invoker);
  const id = `confirm-dialog-${++nextId}`;

  const dialog = el('dialog', { className: 'confirm-dialog', attrs: { 'aria-labelledby': `${id}-message` } });
  const message = el('p', { className: 'confirm-dialog__message', text: options.message, attrs: { id: `${id}-message` } });
  const cancel = el('button', { className: 'button', text: 'Cancel', attrs: { type: 'button' } });
  const confirm = el('button', {
    className: `button${options.destructive ? ' button--danger' : ''}`,
    text: options.confirmLabel,
    attrs: { type: 'button' }
  });
  const actions = el('div', { className: 'confirm-dialog__actions' }, cancel, confirm);
  dialog.append(message, actions);

  const nativeModal = typeof dialog.showModal === 'function';

  return new Promise<boolean>((resolve, reject) => {
    let settled = false;
    let ownerWatch: MutationObserver | null = null;
    const settle = (confirmed: boolean): void => {
      if (settled) {
        return;
      }

      settled = true;
      active = null;
      document.removeEventListener('keydown', onFallbackKey, true);
      ownerWatch?.disconnect();
      if (nativeModal && dialog.open) {
        dialog.close();
      }
      dialog.remove();

      // The invoking control may have been replaced by a refresh while the dialog was open; find its successor by key.
      const target = invoker?.isConnected
        ? invoker
        : invokerKey
          ? Array.from(document.querySelectorAll<HTMLElement>('[data-focus-key]')).find((candidate) => candidate.dataset.focusKey === invokerKey) ?? null
          : null;
      if (target && !(target as HTMLButtonElement).disabled) {
        target.focus({ preventScroll: true });
      }

      resolve(confirmed);
      document.dispatchEvent(new CustomEvent(CONFIRM_CLOSED_EVENT));
    };

    // Without native modal support Escape is not handled by the platform.
    function onFallbackKey(event: KeyboardEvent): void {
      if (event.key === 'Escape') {
        event.preventDefault();
        settle(false);
      }
    }

    cancel.addEventListener('click', () => settle(false));
    confirm.addEventListener('click', () => settle(true));
    // Escape fires `cancel` on a native modal; the dialog is closed here, once, by settle.
    dialog.addEventListener('cancel', (event) => {
      event.preventDefault();
      settle(false);
    });
    dialog.addEventListener('close', () => settle(false));

    try {
      active = { dialog, settle };
      document.body.append(dialog);
      if (nativeModal) {
        dialog.showModal();
      } else {
        dialog.setAttribute('open', '');
        dialog.setAttribute('aria-modal', 'true');
        document.addEventListener('keydown', onFallbackKey, true);
      }

      // Removing an open modal from the page fires no close event, so the page itself is watched: the dialog going
      // away, or the view it belongs to going away, is an unconfirmed close.
      const owner = options.owner?.isConnected ? options.owner : null;
      ownerWatch = new MutationObserver(() => {
        if (!dialog.isConnected || (owner && !owner.isConnected)) {
          settle(false);
        }
      });
      ownerWatch.observe(document.body, { childList: true, subtree: true });

      const focusConfirm = (options.initialFocus ?? (options.destructive ? 'cancel' : 'confirm')) === 'confirm';
      (focusConfirm ? confirm : cancel).focus();
    } catch (error) {
      // Never leave a half-built dialog registered: it would refuse every later confirmation.
      settled = true;
      active = null;
      document.removeEventListener('keydown', onFallbackKey, true);
      ownerWatch?.disconnect();
      dialog.remove();
      reject(error);
    }
  });
}

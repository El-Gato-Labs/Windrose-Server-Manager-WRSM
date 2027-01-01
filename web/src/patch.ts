import { CONFIRM_CLOSED_EVENT, isConfirmDialogOpen } from './confirmDialog';

/*
 * Helpers for views that poll. A poll must not replace an element whose state did not change: a replaced button drops
 * a click that is in flight, focus, a text selection, an open <select> and hover. Views keep their elements and either
 * patch display-only regions in place (morphElement) or rebuild only the regions whose inputs changed (createSlotList).
 */

const NAME_ATTR = 'data-lucide';

// An icon is swapped for its <svg> after render; the swapped element is the same icon, so it is left alone.
function sameIcon(target: Node, source: Node): boolean {
  if (!(target instanceof Element) || !(source instanceof Element)) {
    return false;
  }

  const iconName = source.getAttribute(NAME_ATTR);
  return iconName !== null && target.getAttribute(NAME_ATTR) === iconName;
}

function sameKind(target: Node, source: Node): boolean {
  if (target.nodeType !== source.nodeType) {
    return false;
  }

  if (target instanceof Element && source instanceof Element) {
    return target.localName === source.localName && target.namespaceURI === source.namespaceURI;
  }

  return true;
}

function syncAttributes(target: Element, source: Element): void {
  for (const name of target.getAttributeNames()) {
    if (!source.hasAttribute(name)) {
      target.removeAttribute(name);
    }
  }

  for (const name of source.getAttributeNames()) {
    const value = source.getAttribute(name) ?? '';
    if (target.getAttribute(name) !== value) {
      target.setAttribute(name, value);
    }
  }
}

function morphNode(target: Node, source: Node): void {
  if (target instanceof Element && source instanceof Element) {
    syncAttributes(target, source);
    morphChildren(target, source);
    return;
  }

  if (target.nodeValue !== source.nodeValue) {
    target.nodeValue = source.nodeValue;
  }
}

/** Makes the children of `target` match those of `source`, reusing existing nodes and writing only what differs. */
export function morphChildren(target: Element, source: Element): void {
  const wanted = Array.from(source.childNodes);
  wanted.forEach((next, index) => {
    const current = target.childNodes[index];
    if (!current) {
      target.appendChild(next);
    } else if (sameIcon(current, next)) {
      return;
    } else if (sameKind(current, next)) {
      morphNode(current, next);
    } else {
      target.replaceChild(next, current);
    }
  });

  while (target.childNodes.length > wanted.length) {
    target.lastChild?.remove();
  }
}

/**
 * Updates `target` in place to look like `source`. Only for display-only regions: nothing in them may hold state the
 * admin typed, because the element is kept and its form values and event listeners are not touched.
 */
export function morphElement(target: Element, source: Element): void {
  syncAttributes(target, source);
  morphChildren(target, source);
}

export type Slot = {
  key: string;
  /** Builds the node; null means the slot is empty. */
  build: () => Node | null;
  /**
   * What the node depends on. The node is kept while the signature is unchanged and rebuilt when it changes.
   * Omitted for a `display` slot, which is patched in place on every update instead.
   */
  signature?: string;
  /** The built node is display-only and is patched in place (see morphElement). */
  display?: boolean;
};

export type SlotList = {
  /** Brings the children of the parent in line with `slots`, keeping every node whose slot did not change. */
  sync: (slots: Slot[]) => void;
};

export function createSlotList(parent: HTMLElement): SlotList {
  const entries = new Map<string, { node: Node | null; signature: string | undefined }>();

  return {
    sync(slots) {
      const wanted: Node[] = [];
      const seen = new Set<string>();
      for (const slot of slots) {
        seen.add(slot.key);
        const entry = entries.get(slot.key);
        let node: Node | null;
        if (entry && !slot.display && entry.signature === slot.signature) {
          node = entry.node;
        } else if (entry && slot.display && entry.node instanceof Element) {
          const fresh = slot.build();
          if (fresh instanceof Element && sameKind(entry.node, fresh)) {
            morphElement(entry.node, fresh);
            node = entry.node;
          } else {
            node = fresh;
            entries.set(slot.key, { node, signature: slot.signature });
          }
        } else {
          node = slot.build();
          entries.set(slot.key, { node, signature: slot.signature });
        }

        if (node) {
          wanted.push(node);
        }
      }

      for (const key of Array.from(entries.keys())) {
        if (!seen.has(key)) {
          entries.delete(key);
        }
      }

      const keep = new Set<Node>(wanted);
      for (const child of Array.from(parent.childNodes)) {
        if (!keep.has(child)) {
          parent.removeChild(child);
        }
      }

      // Nodes already in place are not touched: moving an element would drop its focus.
      wanted.forEach((node, index) => {
        if (parent.childNodes[index] !== node) {
          parent.insertBefore(node, parent.childNodes[index] ?? null);
        }
      });
    }
  };
}

// A button that stays held for longer than this is taken as a release that was never reported (outside the window).
const HELD_POINTER_LIMIT_MS = 10_000;

export type UpdateGate = {
  /** Runs `update` now, or right after the pointer is released / the confirmation closes. A newer update replaces a waiting one. */
  run: (update: () => void) => void;
};

/**
 * Holds back a view's re-render while a pointer button is down inside it or a confirmation is open, so a click that
 * has begun lands on the element it started on. The update is applied right after.
 */
export function createUpdateGate(root: HTMLElement): UpdateGate {
  let heldSince: number | null = null;
  let pending: (() => void) | null = null;
  let flushTimer: ReturnType<typeof setTimeout> | null = null;

  const blocked = (): boolean =>
    isConfirmDialogOpen() || (heldSince !== null && Date.now() - heldSince < HELD_POINTER_LIMIT_MS);

  function flush(): void {
    flushTimer = null;
    if (!pending || blocked()) {
      return;
    }

    const update = pending;
    pending = null;
    document.removeEventListener(CONFIRM_CLOSED_EVENT, scheduleFlush);
    // A view that left the page in the meantime is read again when it comes back; the old snapshot is not painted into it.
    if (root.isConnected) {
      update();
    }
  }

  // After the event loop turns, so the click that ended the press has been handled before the view changes.
  function scheduleFlush(): void {
    if (flushTimer === null) {
      flushTimer = setTimeout(flush, 0);
    }
  }

  function release(): void {
    heldSince = null;
    document.removeEventListener('pointerup', release, true);
    document.removeEventListener('pointercancel', release, true);
    scheduleFlush();
  }

  root.addEventListener('pointerdown', () => {
    if (heldSince === null) {
      document.addEventListener('pointerup', release, true);
      document.addEventListener('pointercancel', release, true);
    }

    heldSince = Date.now();
  }, true);

  return {
    run(update) {
      if (!blocked()) {
        pending = null;
        update();
        return;
      }

      pending = update;
      document.addEventListener(CONFIRM_CLOSED_EVENT, scheduleFlush);
    }
  };
}

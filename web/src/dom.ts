export type Child = Node | string | number | boolean | null | undefined;

type ElementOptions = {
  className?: string;
  text?: string;
  attrs?: Record<string, string | number | boolean | null | undefined>;
};

export type ViewContext = {
  csrfToken: string | null;
  refresh: () => void;
  navigate?: (view: string, focusId?: string) => void;
  setActiveServerName?: (name: string | null) => void;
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

export function workspace(title: string, meta?: string): HTMLElement {
  const root = el('section', { className: 'workspace', attrs: { 'aria-label': title } });
  const header = el('div', { className: 'workspace-header' });
  append(header, el('h2', { text: title }));
  if (meta) {
    append(header, el('span', { text: meta }));
  }
  append(root, header);
  return root;
}

export function readOnlyNotice(csrfToken: string | null, message: string): HTMLElement | null {
  return csrfToken ? null : el('p', { className: 'state state--readonly', text: message });
}

export function tableScroll(table: HTMLTableElement): HTMLElement {
  return el('div', { className: 'table-scroll' }, table);
}

export function inFlightGuard(controls: DisableableControl[], action: () => Promise<void>): () => void {
  let inFlight = false;
  return () => {
    if (inFlight) {
      return;
    }

    inFlight = true;
    const previous = controls.map((control) => control.disabled);
    controls.forEach((control) => {
      control.disabled = true;
    });

    void action().finally(() => {
      controls.forEach((control, index) => {
        control.disabled = previous[index] ?? false;
      });
      inFlight = false;
    });
  };
}

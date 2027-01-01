import type { ServerMetrics } from '../api';
import { append, el } from '../dom';

/** How far back the charts reach. A reading older than this is dropped. */
export const METRIC_WINDOW_MS = 5 * 60 * 1000;
/** Readings further apart than this were not taken one after the other, so no line is drawn between them. */
const METRIC_GAP_MS = 20 * 1000;
const SVG_NS = 'http://www.w3.org/2000/svg';

type Sample = { at: number; percent: number };

export type MetricsPanel = {
  element: HTMLElement;
  /** Null when the metrics could not be read. */
  show: (metrics: ServerMetrics | null) => void;
  /** Adds a reading to the charts: once per read, because the same reading can be shown more than once. */
  record: (metrics: ServerMetrics | null, at?: number) => void;
};

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) {
    return 'Unknown';
  }

  const gib = bytes / 1024 / 1024 / 1024;
  return gib >= 1 ? `${gib.toFixed(1)} GB` : `${(bytes / 1024 / 1024).toFixed(0)} MB`;
}

export function clampPercent(value: number): number {
  return Number.isFinite(value) ? Math.max(0, Math.min(100, value)) : 0;
}

function share(part: number, whole: number): number {
  return whole > 0 ? clampPercent((part * 100) / whole) : 0;
}

function setText(element: HTMLElement, text: string): void {
  if (element.textContent !== text) {
    element.textContent = text;
  }
}

function svgElement(name: string, attributes: Record<string, string>): SVGElement {
  const element = document.createElementNS(SVG_NS, name);
  for (const [attribute, value] of Object.entries(attributes)) {
    element.setAttribute(attribute, value);
  }

  return element;
}

// Splits the readings where one or more are missing, such as while the page was in the background.
function unbrokenRuns(samples: Sample[]): Sample[][] {
  const runs: Sample[][] = [];
  let previous: Sample | null = null;
  for (const sample of samples) {
    if (!previous || sample.at - previous.at > METRIC_GAP_MS) {
      runs.push([]);
    }

    runs[runs.length - 1]?.push(sample);
    previous = sample;
  }

  return runs;
}

type Chart = { element: HTMLElement; show: (value: string, detail?: string) => void };

function chartFrame(label: string): { root: HTMLElement; value: HTMLElement } {
  const value = el('strong');
  const root = el('div', { className: 'metric-chart' },
    el('div', { className: 'metric-chart__heading' }, el('span', { text: label }), value));
  return { root, value };
}

// The last five minutes as a line on a fixed scale of 0 to 100 percent. Pointing at it reads out a moment.
function createHistoryChart(label: string): Chart & { record: (percent: number, at: number) => void } {
  const { root, value } = chartFrame(label);
  const samples: Sample[] = [];
  const drawing = svgElement('svg', { viewBox: '0 0 100 100', preserveAspectRatio: 'none', 'aria-hidden': 'true' });
  const cursor = el('div', { className: 'metric-chart__cursor' });
  const plot = el('div', { className: 'metric-chart__plot' });
  const range = el('span', { text: '5 minutes' });
  const readout = el('span', { text: 'Now' });
  let latest = '';
  let pointer: number | null = null;
  cursor.hidden = true;
  append(plot, drawing, cursor);
  append(root, plot, el('div', { className: 'metric-chart__meta', attrs: { 'aria-hidden': 'true' } }, range, readout));

  const end = (): number => samples[samples.length - 1]?.at ?? 0;
  const x = (sample: Sample): number => 100 - ((end() - sample.at) / METRIC_WINDOW_MS) * 100;

  function draw(): void {
    const shapes: SVGElement[] = [];
    for (const run of unbrokenRuns(samples)) {
      const points = run.map((sample) => `${x(sample).toFixed(2)},${(100 - sample.percent).toFixed(2)}`);
      const first = run[0] as Sample;
      const last = run[run.length - 1] as Sample;
      // A single reading has no length of its own; it is drawn as a dot by the round end of the line.
      const line = points.length === 1 ? [points[0], points[0]] : points;
      shapes.push(
        svgElement('polygon', {
          class: 'metric-chart__area',
          points: `${x(first).toFixed(2)},100 ${points.join(' ')} ${x(last).toFixed(2)},100`
        }),
        svgElement('polyline', { class: 'metric-chart__line', points: line.join(' ') })
      );
    }

    drawing.replaceChildren(...shapes);
  }

  function point(): void {
    const at = pointer;
    const nearest = at === null
      ? null
      : samples.reduce<Sample | null>((best, sample) => !best || Math.abs(x(sample) - at) < Math.abs(x(best) - at) ? sample : best, null);
    cursor.hidden = nearest === null;
    if (!nearest) {
      setText(value, latest);
      setText(readout, 'Now');
      return;
    }

    cursor.style.left = `${x(nearest)}%`;
    cursor.style.setProperty('--point-top', `${100 - nearest.percent}%`);
    setText(value, `${nearest.percent.toFixed(1)}%`);
    setText(readout, new Date(nearest.at).toLocaleTimeString());
  }

  plot.addEventListener('pointermove', (event) => {
    const box = plot.getBoundingClientRect();
    pointer = box.width > 0 ? ((event.clientX - box.left) / box.width) * 100 : null;
    point();
  });
  const leave = (): void => {
    pointer = null;
    point();
  };
  plot.addEventListener('pointerleave', leave);
  plot.addEventListener('pointercancel', leave);

  return {
    element: root,
    show: (text) => {
      latest = text;
      point();
    },
    record: (percent, at) => {
      samples.push({ at, percent: clampPercent(percent) });
      while (samples[0] && at - samples[0].at > METRIC_WINDOW_MS) {
        samples.shift();
      }

      draw();
    }
  };
}

// Free space barely moves while anyone watches, so the disk shows how full it is and no history.
function createDiskMeter(): { element: HTMLElement; show: (value: string, detail: string, percent: number) => void } {
  const { root, value } = chartFrame('Disk');
  const fill = el('span');
  const detail = el('span');
  append(
    root,
    el('div', { className: 'metric-chart__track', attrs: { 'aria-hidden': 'true' } }, fill),
    el('div', { className: 'metric-chart__meta' }, detail)
  );
  return {
    element: root,
    show: (text, detailText, percent) => {
      setText(value, text);
      setText(detail, detailText);
      fill.style.width = `${clampPercent(percent)}%`;
    }
  };
}

/** The processor, memory and disk of the PC. Kept between reads, so pointing at a chart is not interrupted by one. */
export function createMetricsPanel(): MetricsPanel {
  const processor = createHistoryChart('PC processor');
  const memory = createHistoryChart('PC memory');
  const disk = createDiskMeter();
  const unavailable = el('p', { className: 'metrics-panel__unavailable', text: 'The metrics of this PC are unavailable.' });
  const element = el('section', { className: 'metrics-panel', attrs: { 'aria-label': 'Host metrics' } }, unavailable);

  return {
    element,
    record: (metrics, at = Date.now()) => {
      if (metrics) {
        processor.record(metrics.host.cpuPercent, at);
        memory.record(share(metrics.host.ramUsedBytes, metrics.host.ramTotalBytes), at);
      }
    },
    show: (metrics) => {
      if (!metrics) {
        element.replaceChildren(unavailable);
        return;
      }

      const { host } = metrics;
      processor.show(`${clampPercent(host.cpuPercent).toFixed(1)}%`);
      memory.show(`${formatBytes(host.ramUsedBytes)} of ${formatBytes(host.ramTotalBytes)}`);
      disk.show(
        `${formatBytes(host.diskFreeBytes)} free`,
        `${host.diskRoot || 'Install drive'} of ${formatBytes(host.diskTotalBytes)}`,
        share(host.diskTotalBytes - host.diskFreeBytes, host.diskTotalBytes)
      );
      if (processor.element.parentElement !== element) {
        element.replaceChildren(processor.element, memory.element, disk.element);
      }
    }
  };
}

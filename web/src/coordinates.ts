type Coordinates = {
  x: number;
  y: number;
  z: number;
};

export function formatCoordinate(value: number): string {
  if (!Number.isFinite(value)) {
    return String(value);
  }

  const text = value.toFixed(3).replace(/\.?0+$/, '');
  return text === '-0' ? '0' : text;
}

export function formatCoordinates(point: Coordinates): string {
  return `${formatCoordinate(point.x)}, ${formatCoordinate(point.y)}, ${formatCoordinate(point.z)}`;
}

/**
 * How the Sea Chart tiles on disk lay out the world, as reported by WindrosePlus in map_coords.json.
 *
 * Both layouts draw the same tile grid (column = image right, row = image down); they differ in which world axis the
 * image axes follow. The formulas mirror WindrosePlus 1.3.17 `server/web/livemap/index.html` (`northUp` CRS) and
 * `tools/generateTiles.ps1`, with image "u" = right and "v" = down:
 *   legacy   (no `orientation` field): u = world X, v = world Y
 *   north-up (`orientation: "north-up"`): u = world Y (east), v = -world X (south)
 * If upstream changes the north-up export (see WindrosePlus issue #121), only `worldToScreen`, `screenToWorld` and
 * `worldBoundsToScreen` below need to change.
 */
export type MapOrientation = 'legacy' | 'north-up';

export const MAP_ORIENTATIONS: readonly MapOrientation[] = ['legacy', 'north-up'];

export type Bounds2D = {
  minX: number;
  maxX: number;
  minY: number;
  maxY: number;
};

/** A point in image space: u grows to the right, v grows downward. */
export type ScreenPoint = {
  u: number;
  v: number;
};

/**
 * Absent (null/undefined) means the tiles predate the orientation field and use the legacy layout.
 * Returns null for any other unrecognised value so callers can refuse to draw rather than guess.
 */
export function parseMapOrientation(value: unknown): MapOrientation | null {
  if (value === undefined || value === null) {
    return 'legacy';
  }

  return typeof value === 'string' && (MAP_ORIENTATIONS as readonly string[]).includes(value)
    ? value as MapOrientation
    : null;
}

export function worldToScreen(orientation: MapOrientation, x: number, y: number): ScreenPoint {
  return orientation === 'north-up'
    ? { u: y, v: -x }
    : { u: x, v: y };
}

export function screenToWorld(orientation: MapOrientation, u: number, v: number): { x: number; y: number } {
  return orientation === 'north-up'
    ? { x: -v, y: u }
    : { x: u, y: v };
}

/** World rectangle -> image-space rectangle (minX/maxX span image u, minY/maxY span image v). */
export function worldBoundsToScreen(orientation: MapOrientation, bounds: Bounds2D): Bounds2D {
  if (orientation !== 'north-up') {
    return bounds;
  }

  return {
    minX: bounds.minY,
    maxX: bounds.maxY,
    minY: -bounds.maxX,
    maxY: -bounds.minX
  };
}

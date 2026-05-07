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

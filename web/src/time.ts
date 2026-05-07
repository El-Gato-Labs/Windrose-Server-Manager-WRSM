const WINDOWS_TIME_ZONE_MAP: Record<string, string> = {
  'UTC': 'UTC',
  'Coordinated Universal Time': 'UTC',
  'Eastern Standard Time': 'America/New_York',
  'Central Standard Time': 'America/Chicago',
  'Mountain Standard Time': 'America/Denver',
  'Pacific Standard Time': 'America/Los_Angeles',
  'Alaskan Standard Time': 'America/Anchorage',
  'Hawaiian Standard Time': 'Pacific/Honolulu',
  'GMT Standard Time': 'Europe/London',
  'W. Europe Standard Time': 'Europe/Berlin',
  'Central Europe Standard Time': 'Europe/Budapest',
  'Romance Standard Time': 'Europe/Paris',
  'Tokyo Standard Time': 'Asia/Tokyo',
  'AUS Eastern Standard Time': 'Australia/Sydney'
};

function isValidTimeZone(timeZone: string): boolean {
  try {
    new Intl.DateTimeFormat(undefined, { timeZone }).format(new Date(0));
    return true;
  } catch {
    return false;
  }
}

export function resolveDisplayTimeZone(timeZoneId?: string | null): string | undefined {
  if (!timeZoneId) {
    return undefined;
  }

  const mapped = WINDOWS_TIME_ZONE_MAP[timeZoneId] ?? timeZoneId;
  return isValidTimeZone(mapped) ? mapped : undefined;
}

export function formatDateTime(value: string | null | undefined, timeZoneId?: string | null): string {
  if (!value) {
    return 'Unknown';
  }

  const date = new Date(value);
  if (Number.isNaN(date.getTime())) {
    return 'Unknown';
  }

  const timeZone = resolveDisplayTimeZone(timeZoneId);
  return new Intl.DateTimeFormat(undefined, {
    dateStyle: 'medium',
    timeStyle: 'medium',
    timeZone
  }).format(date);
}

export function formatEmbeddedIsoDateTimes(value: string, timeZoneId?: string | null): string {
  return value.replace(
    /\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})/g,
    (match) => formatDateTime(match, timeZoneId)
  );
}

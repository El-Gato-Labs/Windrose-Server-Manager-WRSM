import type { SettingsState } from '../api';
import { append, el } from '../dom';
import { resolveDisplayTimeZone } from '../time';

const DAY_MINUTES = 1440;
const HOUR_LABELS = [0, 6, 12, 18, 24];

// Minutes since midnight in the zone; the browser's own zone when the configured one is not known to it.
export function minuteOfDay(at: Date, timeZoneId: string | null | undefined): number {
  const parts = new Intl.DateTimeFormat('en-GB', {
    hour: '2-digit',
    minute: '2-digit',
    hourCycle: 'h23',
    timeZone: resolveDisplayTimeZone(timeZoneId)
  }).formatToParts(at);
  const read = (type: string): number => Number(parts.find((part) => part.type === type)?.value ?? 0);
  return read('hour') * 60 + read('minute');
}

export function parseTimeOfDay(value: string): number | null {
  const match = /^(\d{1,2}):(\d{2})/.exec(value);
  if (!match) {
    return null;
  }

  const minutes = Number(match[1]) * 60 + Number(match[2]);
  return Number(match[1]) < 24 && Number(match[2]) < 60 ? minutes : null;
}

function wrap(minutes: number): number {
  return ((minutes % DAY_MINUTES) + DAY_MINUTES) % DAY_MINUTES;
}

// Where a time of day in one zone falls on the day of another. It goes through the moment itself, so a clock change
// between now and then in either zone is taken into account.
function placeInZone(minutes: number, from: string, to: string, now: Date): number {
  const MINUTE_MS = 60_000;
  let at = now.getTime() + (minutes - minuteOfDay(now, from)) * MINUTE_MS;
  at += (wrap(minutes - minuteOfDay(new Date(at), from) + DAY_MINUTES / 2) - DAY_MINUTES / 2) * MINUTE_MS;
  return minuteOfDay(new Date(at), to);
}

function place(className: string, minutes: number): HTMLElement {
  const mark = el('span', { className });
  mark.style.left = `${(minutes * 100 / DAY_MINUTES).toFixed(2)}%`;
  return mark;
}

// The day as a ruler: where it is now, and when WRSM acts next. The times themselves are written out below it, so the
// ruler is a picture of them and hidden from assistive technology.
export function renderWatchRuler(settings: SettingsState, now: Date): HTMLElement {
  const restart = settings.operations.scheduledRestart;
  const backups = settings.backups;
  const zone = restart.effectiveTimeZoneId || restart.timeZoneId;
  const nowMinutes = minuteOfDay(now, zone);
  // Backups can be set in another time zone than the restart; the ruler shows the day of the restart's zone. Without
  // knowing both zones a backup cannot be placed, and its time below the ruler is all there is to show.
  const backupZone = backups.effectiveTimeZoneId || backups.timeZoneId;
  const sameZone = backupZone === zone;
  const placeable = sameZone || Boolean(resolveDisplayTimeZone(backupZone) && resolveDisplayTimeZone(zone));
  const placeBackup = (minutes: number): number => sameZone ? minutes : placeInZone(minutes, backupZone, zone, now);
  const track = el('div', { className: 'watch-ruler__track' });
  if (backups.hourlyEnabled && placeable) {
    for (let hour = 0; hour < 24; hour += 1) {
      append(track, place('watch-ruler__mark watch-ruler__mark--hourly', placeBackup(hour * 60 + backups.hourlyMinute)));
    }
  }

  const daily = parseTimeOfDay(backups.dailyTimeOfDay);
  if (backups.dailyEnabled && placeable && daily !== null) {
    append(track, place('watch-ruler__mark watch-ruler__mark--daily', placeBackup(daily)));
  }

  const restartAt = parseTimeOfDay(restart.timeOfDay);
  if (restart.enabled && restartAt !== null) {
    append(track, place('watch-ruler__mark watch-ruler__mark--restart', restartAt));
  }

  append(track, place('watch-ruler__now', nowMinutes));
  const hours = el('div', { className: 'watch-ruler__hours' });
  for (const hour of HOUR_LABELS) {
    const label = place('', hour * 60);
    label.textContent = `${String(hour).padStart(2, '0')}:00`;
    append(hours, label);
  }

  const time = `${String(Math.floor(nowMinutes / 60)).padStart(2, '0')}:${String(nowMinutes % 60).padStart(2, '0')}`;
  const caption = place('watch-ruler__clock', nowMinutes);
  caption.textContent = `Now ${time}`;
  // Slides from left- to right-aligned over the day, so it stays within the ruler around midnight.
  caption.style.transform = `translateX(-${caption.style.left})`;
  return el('div', { className: 'watch-ruler', attrs: { 'aria-hidden': 'true' } }, caption, track, hours);
}

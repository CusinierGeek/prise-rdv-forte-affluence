// Times are stored in UTC and displayed in the campaign's time zone, not the browser's.

export function dayKey(iso: string, timeZone: string) {
  return new Intl.DateTimeFormat("en-CA", { timeZone, year: "numeric", month: "2-digit", day: "2-digit" }).format(new Date(iso));
}

export function formatDay(iso: string, timeZone: string, locale = "fr-CA") {
  const s = new Intl.DateTimeFormat(locale, { timeZone, weekday: "long", day: "numeric", month: "long" }).format(new Date(iso));
  return s.charAt(0).toUpperCase() + s.slice(1);
}

export function formatTime(iso: string, timeZone: string, locale = "fr-CA") {
  return new Intl.DateTimeFormat(locale, { timeZone, hour: "numeric", minute: "2-digit" }).format(new Date(iso));
}

export function formatFull(iso: string, timeZone: string, locale = "fr-CA") {
  return `${formatDay(iso, timeZone, locale)} à ${formatTime(iso, timeZone, locale)}`;
}

/** Same as formatFull, for use inside a sentence ("Réserver lundi 14 décembre à 9 h 30"). */
export function formatFullInline(iso: string, timeZone: string, locale = "fr-CA") {
  const day = formatDay(iso, timeZone, locale);
  // Non-breaking spaces inside the time, so "9 h 30" never wraps across two lines.
  const time = formatTime(iso, timeZone, locale).replace(/\s/g, " ");
  return `${day.charAt(0).toLocaleLowerCase(locale) + day.slice(1)} à ${time}`;
}

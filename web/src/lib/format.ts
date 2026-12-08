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

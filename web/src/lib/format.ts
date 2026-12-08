// Times are stored in UTC and displayed in the campaign's time zone, not the browser's.

export function dayKey(iso: string, timeZone: string) {
  return new Intl.DateTimeFormat("en-CA", { timeZone, year: "numeric", month: "2-digit", day: "2-digit" }).format(new Date(iso));
}

/** The day as the locale writes it mid-sentence ("lundi 14 décembre", "Monday, December 14"). */
function dayInline(iso: string, timeZone: string, locale: string) {
  return new Intl.DateTimeFormat(locale, { timeZone, weekday: "long", day: "numeric", month: "long" }).format(new Date(iso));
}

/** The day as a heading: always capitalized. */
export function formatDay(iso: string, timeZone: string, locale = "fr-CA") {
  const s = dayInline(iso, timeZone, locale);
  return s.charAt(0).toLocaleUpperCase(locale) + s.slice(1);
}

export function formatTime(iso: string, timeZone: string, locale = "fr-CA") {
  return new Intl.DateTimeFormat(locale, { timeZone, hour: "numeric", minute: "2-digit" }).format(new Date(iso));
}

/** Day and time in one Intl call, so the connector is localized ("à" in French, "at" in English). */
function fullInline(iso: string, timeZone: string, locale: string) {
  const parts = new Intl.DateTimeFormat(locale, {
    timeZone, weekday: "long", day: "numeric", month: "long", hour: "numeric", minute: "2-digit",
  }).formatToParts(new Date(iso));
  const hour = parts.findIndex((p) => p.type === "hour");
  // Non-breaking spaces inside the time, so "9 h 30" or "9:30 a.m." never wraps across two lines.
  return parts.map((p, i) => (i >= hour ? p.value.replace(/\s/g, " ") : p.value)).join("");
}

export function formatFull(iso: string, timeZone: string, locale = "fr-CA") {
  const s = fullInline(iso, timeZone, locale);
  return s.charAt(0).toLocaleUpperCase(locale) + s.slice(1);
}

/** Same as formatFull, for use inside a sentence ("Réserver lundi 14 décembre à 9 h 30"):
 *  keeps the locale's own casing, lowercase weekday in French, capitalized in English. */
export function formatFullInline(iso: string, timeZone: string, locale = "fr-CA") {
  return fullInline(iso, timeZone, locale);
}

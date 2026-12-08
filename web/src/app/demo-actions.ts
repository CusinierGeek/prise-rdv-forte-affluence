"use server";

import { redirect } from "next/navigation";
import { addOutlookMeeting, createDemoLink } from "@/lib/api";
import { formatFullInline } from "@/lib/format";

const ALLOWED_MINUTES = [30, 60, 120];

export type FormResult = { ok: boolean; text: string } | null;

export async function openAsNewCandidate(_prev: FormResult, formData: FormData): Promise<FormResult> {
  let token: string;
  try {
    token = await createDemoLink(String(formData.get("tenant")));
  } catch (e) {
    return { ok: false, text: `Le lien n’a pas été créé : ${e instanceof Error ? e.message : "l’API ne répond pas"}.` };
  }
  // Outside the try: redirect() works by throwing, and must not be caught.
  redirect(`/reserver/${token}`);
}

/** Simulates the interviewer adding a meeting in Outlook; the API then receives the Graph notification. */
export async function blockInOutlook(_prev: FormResult, formData: FormData): Promise<FormResult> {
  const mailbox = String(formData.get("mailbox") ?? "");
  const minutes = Number(formData.get("minutes") ?? 60);
  // Browsers may add seconds ("2027-01-11T09:00:00"): keep minutes precision.
  const local = String(formData.get("startsAtLocal") ?? "").slice(0, 16);
  // Server Actions are public endpoints: never trust the browser's validation.
  if (!mailbox || !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}$/.test(local) || !ALLOWED_MINUTES.includes(minutes)) {
    return { ok: false, text: "La rencontre n’a pas été ajoutée : vérifiez l’intervieweur, la date et la durée." };
  }
  let startsAt: string;
  try {
    startsAt = zonedToUtc(local, "America/Toronto");
    await addOutlookMeeting(String(formData.get("tenant")), mailbox, startsAt, minutes);
  } catch (e) {
    return { ok: false, text: `La rencontre n’a pas été ajoutée : ${e instanceof Error ? e.message : "l’API ne répond pas"}.` };
  }
  const duration = minutes >= 60 ? `${minutes / 60} h` : `${minutes} min`;
  return { ok: true, text: `Ajoutée à l’agenda de ${mailbox.split("@")[0]} : ${formatFullInline(startsAt, "America/Toronto")} (${duration}).` };
}

/** "2027-01-11T09:00" entered in Toronto time → UTC instant (handles daylight saving time). Throws on an invalid date. */
function zonedToUtc(local: string, timeZone: string) {
  const asUtc = new Date(`${local}:00Z`);
  if (Number.isNaN(asUtc.getTime())) throw new Error("date invalide");
  const parts = new Intl.DateTimeFormat("en-US", {
    timeZone, hourCycle: "h23", year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit",
  }).formatToParts(asUtc);
  const get = (type: string) => Number(parts.find((p) => p.type === type)?.value);
  const wallClock = Date.UTC(get("year"), get("month") - 1, get("day"), get("hour"), get("minute"));
  return new Date(asUtc.getTime() - (wallClock - asUtc.getTime())).toISOString();
}

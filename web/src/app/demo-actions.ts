"use server";

import { redirect } from "next/navigation";
import { addOutlookMeeting, createDemoLink } from "@/lib/api";
import { formatFullInline } from "@/lib/format";

export type OutlookResult = { ok: boolean; text: string } | null;

export async function openAsNewCandidate(formData: FormData) {
  const token = await createDemoLink(String(formData.get("tenant")));
  redirect(`/reserver/${token}`);
}

/** Simulates the interviewer adding a meeting in Outlook; the API then receives the Graph notification. */
export async function blockInOutlook(_prev: OutlookResult, formData: FormData): Promise<OutlookResult> {
  const mailbox = String(formData.get("mailbox"));
  const minutes = Number(formData.get("minutes") ?? 60);
  const startsAt = zonedToUtc(String(formData.get("startsAtLocal")), "America/Toronto");
  try {
    await addOutlookMeeting(String(formData.get("tenant")), mailbox, startsAt, minutes);
  } catch (e) {
    return { ok: false, text: `La rencontre n’a pas été ajoutée : ${e instanceof Error ? e.message : "l’API ne répond pas"}.` };
  }
  const duration = minutes >= 60 ? `${minutes / 60} h` : `${minutes} min`;
  return { ok: true, text: `Ajoutée à l’agenda de ${mailbox.split("@")[0]} : ${formatFullInline(startsAt, "America/Toronto")} (${duration}).` };
}

/** "2027-01-11T09:00" entered in Toronto time → UTC instant (handles daylight saving time). */
function zonedToUtc(local: string, timeZone: string) {
  const asUtc = new Date(`${local}:00Z`);
  const parts = new Intl.DateTimeFormat("en-US", {
    timeZone, hourCycle: "h23", year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit",
  }).formatToParts(asUtc);
  const get = (type: string) => Number(parts.find((p) => p.type === type)?.value);
  const wallClock = Date.UTC(get("year"), get("month") - 1, get("day"), get("hour"), get("minute"));
  return new Date(asUtc.getTime() - (wallClock - asUtc.getTime())).toISOString();
}

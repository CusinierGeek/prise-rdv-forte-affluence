"use server";

import { redirect } from "next/navigation";
import { addOutlookMeeting, createDemoLink } from "@/lib/api";

export async function openAsNewCandidate(formData: FormData) {
  const token = await createDemoLink(String(formData.get("tenant")));
  redirect(`/reserver/${token}`);
}

/** Simule l'intervieweur qui ajoute une rencontre dans Outlook ; l'API reçoit ensuite la notification Graph. */
export async function blockInOutlook(formData: FormData) {
  await addOutlookMeeting(
    String(formData.get("tenant")),
    String(formData.get("mailbox")),
    zonedToUtc(String(formData.get("startsAtLocal")), "America/Toronto"),
    Number(formData.get("minutes") ?? 60),
  );
}

/** « 2027-01-11T09:00 » saisi à l'heure de Toronto → instant UTC (gère l'heure d'été). */
function zonedToUtc(local: string, timeZone: string) {
  const asUtc = new Date(`${local}:00Z`);
  const parts = new Intl.DateTimeFormat("en-US", {
    timeZone, hourCycle: "h23", year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit",
  }).formatToParts(asUtc);
  const get = (type: string) => Number(parts.find((p) => p.type === type)?.value);
  const wallClock = Date.UTC(get("year"), get("month") - 1, get("day"), get("hour"), get("minute"));
  return new Date(asUtc.getTime() - (wallClock - asUtc.getTime())).toISOString();
}

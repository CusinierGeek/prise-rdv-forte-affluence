"use server";

import { postBooking, postCancel, type BookingView, type TimeOption } from "@/lib/api";

// Les Server Actions sont des points d'entrée POST publics : elles ne font que relayer le jeton,
// que l'API valide (signature HMAC, expiration, locataire). Aucune décision d'autorisation ici.

export type BookResult =
  | { kind: "booked"; booking: BookingView }
  | { kind: "taken"; alternatives: TimeOption[] }
  | { kind: "full" }
  | { kind: "busy" }
  | { kind: "invalid" };

export async function bookAction(token: string, startsAt: string | null, firstAvailable: boolean): Promise<BookResult> {
  const res = await postBooking(token, { startsAt, firstAvailable });
  if (res.status === 429) return { kind: "busy" };
  if (res.status === 401) return { kind: "invalid" };
  const { outcome, booking, alternatives } = res.data;
  if ((outcome === "Booked" || outcome === "AlreadyBooked") && booking) return { kind: "booked", booking };
  if (outcome === "SlotTaken" && alternatives.length > 0) return { kind: "taken", alternatives };
  return { kind: "full" };
}

export async function cancelAction(token: string): Promise<boolean> {
  return postCancel(token);
}

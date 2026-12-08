"use server";

import { postBooking, postCancel, type BookingView, type TimeOption } from "@/lib/api";

// Server Actions are public POST endpoints: they only relay the token,
// which the API validates (HMAC signature, expiry, tenant). No authorization decision here.

export type BookResult =
  | { kind: "booked"; booking: BookingView }
  | { kind: "taken"; alternatives: TimeOption[] }
  | { kind: "full" }
  | { kind: "gone" }
  | { kind: "busy" }
  | { kind: "invalid" };

export async function bookAction(token: string, startsAt: string | null, firstAvailable: boolean): Promise<BookResult> {
  const res = await postBooking(token, { startsAt, firstAvailable });
  if (res.status === 429) return { kind: "busy" };
  if (res.status === 401) return { kind: "invalid" };
  const { outcome, booking, alternatives } = res.data;
  if ((outcome === "Booked" || outcome === "AlreadyBooked") && booking) return { kind: "booked", booking };
  if (outcome === "SlotTaken") return alternatives.length > 0 ? { kind: "taken", alternatives } : { kind: "full" };
  // NotFound: no interview exists at this time any more (the campaign changed since the page loaded).
  return { kind: "gone" };
}

export async function cancelAction(token: string): Promise<boolean> {
  return postCancel(token);
}

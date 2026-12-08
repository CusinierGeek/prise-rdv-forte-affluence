"use server";

import { postBooking, postCancel, type BookingView, type CancelOutcome, type TimeOption } from "@/lib/api";

// Server Actions are public POST endpoints: they only relay the token,
// which the API validates (HMAC signature, expiry, tenant). No authorization decision here.

export type BookResult =
  | { kind: "booked"; booking: BookingView }
  | { kind: "taken"; alternatives: TimeOption[] }
  | { kind: "full" }
  | { kind: "gone" }
  | { kind: "busy" }
  | { kind: "invalid" }
  // The server state changed under us (e.g. a cancel raced this booking): the page must be reloaded.
  | { kind: "stale" };

export async function bookAction(token: string, startsAt: string | null, firstAvailable: boolean): Promise<BookResult> {
  const res = await postBooking(token, { startsAt, firstAvailable });
  if (res.status === 429) return { kind: "busy" };
  if (res.status === 401) return { kind: "invalid" };
  const { outcome, booking, alternatives } = res.data;
  // Only a confirmed booking counts: AlreadyBooked can return a NeedsReschedule booking after a race.
  if ((outcome === "Booked" || outcome === "AlreadyBooked") && booking?.status === "Confirmed") return { kind: "booked", booking };
  if (outcome === "SlotTaken") return alternatives.length > 0 ? { kind: "taken", alternatives } : { kind: "full" };
  if (outcome === "NotFound") {
    // First available: no slot left at all. A specific time: that time no longer exists (the campaign changed).
    return firstAvailable || startsAt === null ? { kind: "full" } : { kind: "gone" };
  }
  // e.g. AlreadyBooked without a confirmed booking: a concurrent cancel or reschedule is in flight.
  return { kind: "stale" };
}

export async function cancelAction(token: string): Promise<CancelOutcome> {
  return postCancel(token);
}

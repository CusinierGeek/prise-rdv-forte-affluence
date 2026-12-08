// Access to the .NET API, server side only (Server Components and Server Actions).
// The browser never talks to the API directly: no CORS, no internal URL exposed.

const API_URL = process.env.API_URL ?? "http://localhost:5080";

export type TimeOption = { startsAt: string; endsAt: string; remaining: number };
export type BookingStatus = "Confirmed" | "NeedsReschedule" | "Cancelled";
export type BookingView = {
  id: string; slotId: string; startsAt: string; endsAt: string; status: BookingStatus;
  /** The interview exists in the interviewer's Exchange calendar: the Teams invitation has been sent. */
  invitationSent: boolean;
};
export type CandidatePage = {
  organization: { name: string; primaryColor: string; locale: string };
  campaign: { name: string; timeZone: string; durationMinutes: number };
  email: string;
  booking: BookingView | null;
  times: TimeOption[];
};
export type BookOutcome = "Booked" | "AlreadyBooked" | "SlotTaken" | "NotFound";
export type BookResponse = { outcome: BookOutcome; booking: BookingView | null; alternatives: TimeOption[] };

export type DemoTenant = { slug: string; name: string; primaryColor: string; conflictResolution: "ReassignThenAsk" | "AskCandidate"; mailboxes: string[] };

async function call(path: string, init?: RequestInit) {
  return fetch(`${API_URL}${path}`, {
    ...init,
    headers: { "content-type": "application/json", ...init?.headers },
    cache: "no-store",
  });
}

/** The API answers its own errors as problem+json; a bare error comes from elsewhere (wrong host, missing route). */
function isProblem(res: Response) {
  return res.headers.get("content-type")?.includes("application/problem+json") ?? false;
}

export async function getCandidatePage(token: string): Promise<CandidatePage | "invalid" | "notfound"> {
  const res = await call(`/api/b/${encodeURIComponent(token)}`);
  if (res.status === 401) return "invalid";
  if (res.status === 404) return "notfound";
  if (!res.ok) throw new Error(`API ${res.status}`);
  return res.json();
}

export async function postBooking(token: string, body: { startsAt: string | null; firstAvailable: boolean }) {
  const res = await call(`/api/b/${encodeURIComponent(token)}/book`, { method: "POST", body: JSON.stringify(body) });
  if (res.status === 429) return { status: 429 as const };
  if (res.status === 401) return { status: 401 as const };
  // A bare 404 (no problem+json) is a wrong API_URL or a missing route, not "no interview at this time":
  // throw so the Booker says the server is not responding instead of "all booked".
  if (res.status === 404 && !isProblem(res)) throw new Error("API 404 (route not found)");
  if ([200, 201, 409, 404].includes(res.status)) {
    const data: BookResponse = res.status === 404 ? { outcome: "NotFound", booking: null, alternatives: [] } : await res.json();
    return { status: res.status as 200 | 201 | 404 | 409, data };
  }
  throw new Error(`API ${res.status}`);
}

/** "gone": there was no active booking left to cancel (cancelled in another tab, or moved by an Outlook conflict). */
export type CancelOutcome = "cancelled" | "gone" | "invalid";

export async function postCancel(token: string): Promise<CancelOutcome> {
  const res = await call(`/api/b/${encodeURIComponent(token)}/cancel`, { method: "POST" });
  if (res.status === 204) return "cancelled";
  // The API answers "No active booking" as problem+json; a bare 404 means a wrong API_URL or a missing route.
  if (res.status === 404 && isProblem(res)) return "gone";
  if (res.status === 401) return "invalid";
  throw new Error(`API ${res.status}`);
}

// --- Demo only ---

export async function getDemoTenants(): Promise<DemoTenant[]> {
  const res = await call("/dev/tenants");
  if (!res.ok) throw new Error(`API ${res.status}`);
  return res.json();
}

export async function createDemoLink(tenant: string): Promise<string> {
  const res = await call("/dev/links", { method: "POST", body: JSON.stringify({ tenant, count: 1 }) });
  if (!res.ok) throw new Error(`API ${res.status}`);
  const [link]: { token?: string }[] = await res.json();
  if (!link?.token) throw new Error("API returned no link");
  return link.token;
}

export async function addOutlookMeeting(tenant: string, mailbox: string, startsAt: string, minutes: number) {
  const res = await call("/dev/outlook/meetings", {
    method: "POST",
    body: JSON.stringify({ tenant, mailbox, startsAt, minutes, subject: "Comité de direction" }),
  });
  if (!res.ok) throw new Error(`API ${res.status}`);
}

// Accès à l'API .NET, uniquement côté serveur (Server Components et Server Actions).
// Le navigateur ne parle jamais directement à l'API : pas de CORS, pas d'URL interne exposée.

const API_URL = process.env.API_URL ?? "http://localhost:5080";

export type TimeOption = { startsAt: string; endsAt: string; remaining: number };
export type BookingStatus = "Confirmed" | "NeedsReschedule" | "Cancelled";
export type BookingView = {
  id: string; slotId: string; startsAt: string; endsAt: string; status: BookingStatus;
  /** L'entrevue existe dans l'agenda Exchange de l'intervieweur : l'invitation Teams est partie. */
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
  if ([200, 201, 409, 404].includes(res.status)) {
    const data: BookResponse = res.status === 404 ? { outcome: "NotFound", booking: null, alternatives: [] } : await res.json();
    return { status: res.status as 200 | 201 | 404 | 409, data };
  }
  throw new Error(`API ${res.status}`);
}

export async function postCancel(token: string) {
  const res = await call(`/api/b/${encodeURIComponent(token)}/cancel`, { method: "POST" });
  return res.status === 204;
}

// --- Démo uniquement ---

export async function getDemoTenants(): Promise<DemoTenant[]> {
  const res = await call("/dev/tenants");
  if (!res.ok) throw new Error(`API ${res.status}`);
  return res.json();
}

export async function createDemoLink(tenant: string): Promise<string> {
  const res = await call("/dev/links", { method: "POST", body: JSON.stringify({ tenant, count: 1 }) });
  const [link] = await res.json();
  return link.token;
}

export async function addOutlookMeeting(tenant: string, mailbox: string, startsAt: string, minutes: number) {
  const res = await call("/dev/outlook/meetings", {
    method: "POST",
    body: JSON.stringify({ tenant, mailbox, startsAt, minutes, subject: "Comité de direction" }),
  });
  if (!res.ok) throw new Error(`API ${res.status}`);
}

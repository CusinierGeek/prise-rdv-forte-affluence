import type { Metadata } from "next";
import { Suspense } from "react";
import { getCandidatePage } from "@/lib/api";
import { Booker } from "./booker";
import { ALREADY_CHANGED } from "./params";

export const metadata: Metadata = { title: "Réserver mon entrevue" };

type SearchParams = Promise<Record<string, string | string[] | undefined>>;

// The page does not await params itself: the shell is served immediately,
// the candidate's data streams in (Next.js 16 Cache Components).
export default function Page({ params, searchParams }: { params: Promise<{ token: string }>; searchParams: SearchParams }) {
  return (
    <main className="shell">
      <Suspense fallback={<Skeleton />}>
        <CandidateBooking params={params} searchParams={searchParams} />
      </Suspense>
    </main>
  );
}

async function CandidateBooking({ params, searchParams }: { params: Promise<{ token: string }>; searchParams: SearchParams }) {
  const { token } = await params;
  // Set by the Booker when a cancel found nothing left to cancel, so the reloaded page can say why it changed.
  const alreadyChanged = (await searchParams)[ALREADY_CHANGED] === "1";
  const page = await getCandidatePage(token);

  if (page === "invalid" || page === "notfound") {
    return (
      <section className="card">
        <h1>Lien invalide ou expiré</h1>
        <p className="muted">Utilisez le lien le plus récent reçu par courriel, ou communiquez avec l’équipe de recrutement.</p>
      </section>
    );
  }

  return (
    <div style={{ "--brand": page.organization.primaryColor } as React.CSSProperties}>
      <header className="brand">
        <span className="dot" aria-hidden />
        <span>{page.organization.name}</span>
      </header>
      <Booker token={token} initial={page} alreadyChanged={alreadyChanged} />
    </div>
  );
}

function Skeleton() {
  return (
    <section className="card" aria-busy="true">
      <div className="skeleton title" />
      <div className="skeleton line" />
      <div className="skeleton grid" />
    </section>
  );
}

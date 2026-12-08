import type { Metadata } from "next";
import { Suspense } from "react";
import { getCandidatePage } from "@/lib/api";
import { Booker } from "./booker";

export const metadata: Metadata = { title: "Réserver mon entrevue" };

// La page n'attend pas les paramètres elle-même : le squelette est servi tout de suite,
// les données du candidat arrivent en streaming (Cache Components de Next.js 16).
export default function Page({ params }: { params: Promise<{ token: string }> }) {
  return (
    <main className="shell">
      <Suspense fallback={<Skeleton />}>
        <CandidateBooking params={params} />
      </Suspense>
    </main>
  );
}

async function CandidateBooking({ params }: { params: Promise<{ token: string }> }) {
  const { token } = await params;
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
      <Booker token={token} initial={page} />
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

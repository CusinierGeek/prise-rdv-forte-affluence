import { Suspense } from "react";
import { getDemoTenants } from "@/lib/api";
import { NewCandidateForm, OutlookForm } from "./tenant-forms";

// Demo page: play the candidate who receives their link, or the interviewer who adds a meeting in Outlook.
export default function Home() {
  return (
    <main className="shell">
      <section className="intro">
        <p className="eyebrow">Démo</p>
        <h1>Mille candidats, la même minute</h1>
        <p className="muted">
          Chaque bouton crée un nouveau candidat et ouvre le lien qu’il recevrait par courriel. Ouvrez-en plusieurs dans
          des onglets pour voir les conflits ; lancez <code>tools/Rentree.LoadTest</code> pour en simuler mille.
        </p>
        <Suspense fallback={<p className="muted">Chargement…</p>}>
          <Tenants />
        </Suspense>
      </section>
    </main>
  );
}

async function Tenants() {
  const tenants = await getDemoTenants().catch(() => null);
  if (!tenants) return <p className="notice error">L’API ne répond pas. Lancez-la : <code>dotnet run --project src/Rentree.Api</code></p>;

  return (
    <div className="tenants">
      {tenants.map((t) => (
        <article key={t.slug} className="tenant" style={{ "--brand": t.primaryColor } as React.CSSProperties}>
          <header className="brand">
            <span className="dot" aria-hidden />
            <span>{t.name}</span>
          </header>
          <p className="muted small">
            Outlook a le dernier mot. En cas de conflit :{" "}
            {t.conflictResolution === "ReassignThenAsk" ? "réattribuer à un collègue libre à la même heure" : "le candidat choisit une autre heure"}
          </p>
          <NewCandidateForm tenant={t.slug} />
          <OutlookForm tenant={t.slug} mailboxes={t.mailboxes} />
        </article>
      ))}
    </div>
  );
}

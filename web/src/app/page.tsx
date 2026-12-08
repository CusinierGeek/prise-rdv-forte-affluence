import { Suspense } from "react";
import { getDemoTenants } from "@/lib/api";
import { blockInOutlook, openAsNewCandidate } from "./demo-actions";

// Page de démonstration : jouer le candidat qui reçoit son lien, ou l'intervieweur qui ajoute une rencontre dans Outlook.
export default function Home() {
  return (
    <main className="shell">
      <section className="card">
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
          <form action={openAsNewCandidate}>
            <input type="hidden" name="tenant" value={t.slug} />
            <button className="primary">Ouvrir comme nouveau candidat</button>
          </form>
          <form action={blockInOutlook} className="outlook">
            <input type="hidden" name="tenant" value={t.slug} />
            <label>
              Intervieweur
              <select name="mailbox" defaultValue={t.mailboxes[0]}>
                {t.mailboxes.map((m) => <option key={m}>{m}</option>)}
              </select>
            </label>
            <label>
              Rencontre Outlook (début, heure de l’Est)
              <input type="datetime-local" name="startsAtLocal" required />
            </label>
            <label>
              Durée
              <select name="minutes" defaultValue="60">
                <option value="30">30 min</option>
                <option value="60">1 h</option>
                <option value="120">2 h</option>
              </select>
            </label>
            <button className="secondary">Ajouter dans Outlook (simulé)</button>
          </form>
        </article>
      ))}
    </div>
  );
}

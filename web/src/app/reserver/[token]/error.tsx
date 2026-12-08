"use client";

// The API failed while loading the candidate's page (5xx, timeout). The link itself may be fine:
// say so, and let the candidate retry without leaving the page.
export default function BookingError({ retry }: { error: unknown; retry: () => void }) {
  return (
    <main className="shell">
      <section className="card" role="alert">
        <h1>La page de réservation ne répond pas</h1>
        <p className="muted">
          Votre lien est peut-être encore valide : le service est très sollicité ou momentanément indisponible.
          Réessayez dans un instant. Si le problème continue, communiquez avec l’équipe de recrutement.
        </p>
        <button className="primary" onClick={() => retry()}>
          Réessayer
        </button>
      </section>
    </main>
  );
}

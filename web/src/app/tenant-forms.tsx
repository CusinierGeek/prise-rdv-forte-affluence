"use client";

import { useActionState, useState } from "react";
import { useFormStatus } from "react-dom";
import { blockInOutlook, openAsNewCandidate, type FormResult } from "./demo-actions";

function Submit({ className, idle, busy }: { className: string; idle: string; busy: string }) {
  const { pending } = useFormStatus();
  return (
    <button className={className} aria-busy={pending} disabled={pending}>
      {pending ? busy : idle}
    </button>
  );
}

function Status({ result }: { result: FormResult }) {
  return (
    <p className={result ? `notice ${result.ok ? "info" : "error"}` : "sr-only"} role="status">
      {result?.text}
    </p>
  );
}

export function NewCandidateForm({ tenant }: { tenant: string }) {
  const [result, action] = useActionState(openAsNewCandidate, null);
  return (
    <form action={action}>
      <input type="hidden" name="tenant" value={tenant} />
      <Submit className="primary" idle="Ouvrir comme nouveau candidat" busy="Création du lien…" />
      <Status result={result} />
    </form>
  );
}

export function OutlookForm({ tenant, mailboxes }: { tenant: string; mailboxes: string[] }) {
  // Controlled fields: React resets uncontrolled fields after every form action, even a failed one,
  // and the user would have to retype everything before retrying.
  const [mailbox, setMailbox] = useState(mailboxes[0] ?? "");
  const [startsAtLocal, setStartsAtLocal] = useState("");
  const [minutes, setMinutes] = useState("60");
  const [result, action] = useActionState(async (prev: FormResult, formData: FormData) => {
    const r = await blockInOutlook(prev, formData);
    // Once added, clear the date: a second click would otherwise create the same meeting twice.
    if (r?.ok) setStartsAtLocal("");
    return r;
  }, null);

  if (mailboxes.length === 0) return <p className="muted small">Aucun intervieweur configuré pour cette organisation.</p>;

  return (
    <form action={action} className="outlook">
      <input type="hidden" name="tenant" value={tenant} />
      <label>
        Intervieweur
        <select name="mailbox" value={mailbox} onChange={(e) => setMailbox(e.target.value)}>
          {mailboxes.map((m) => <option key={m}>{m}</option>)}
        </select>
      </label>
      <label>
        Rencontre Outlook (début, heure de l’Est)
        <input type="datetime-local" name="startsAtLocal" required value={startsAtLocal} onChange={(e) => setStartsAtLocal(e.target.value)} />
      </label>
      <label>
        Durée
        <select name="minutes" value={minutes} onChange={(e) => setMinutes(e.target.value)}>
          <option value="30">30 min</option>
          <option value="60">1 h</option>
          <option value="120">2 h</option>
        </select>
      </label>
      <Submit className="secondary" idle="Ajouter dans Outlook (simulé)" busy="Ajout…" />
      <Status result={result} />
    </form>
  );
}

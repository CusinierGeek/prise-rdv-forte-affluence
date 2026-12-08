"use client";

import { useActionState } from "react";
import { useFormStatus } from "react-dom";
import { blockInOutlook, openAsNewCandidate } from "./demo-actions";

function Submit({ className, idle, busy }: { className: string; idle: string; busy: string }) {
  const { pending } = useFormStatus();
  return (
    <button className={className} aria-busy={pending} disabled={pending}>
      {pending ? busy : idle}
    </button>
  );
}

export function NewCandidateForm({ tenant }: { tenant: string }) {
  return (
    <form action={openAsNewCandidate}>
      <input type="hidden" name="tenant" value={tenant} />
      <Submit className="primary" idle="Ouvrir comme nouveau candidat" busy="Création du lien…" />
    </form>
  );
}

export function OutlookForm({ tenant, mailboxes }: { tenant: string; mailboxes: string[] }) {
  const [result, action] = useActionState(blockInOutlook, null);
  return (
    <form action={action} className="outlook">
      <input type="hidden" name="tenant" value={tenant} />
      <label>
        Intervieweur
        <select name="mailbox" defaultValue={mailboxes[0]}>
          {mailboxes.map((m) => <option key={m}>{m}</option>)}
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
      <Submit className="secondary" idle="Ajouter dans Outlook (simulé)" busy="Ajout…" />
      <p className={result ? `notice ${result.ok ? "info" : "error"}` : "sr-only"} role="status">
        {result?.text}
      </p>
    </form>
  );
}

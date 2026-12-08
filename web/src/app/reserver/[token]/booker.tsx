"use client";

import { useMemo, useState, useTransition } from "react";
import type { BookingView, CandidatePage, TimeOption } from "@/lib/api";
import { dayKey, formatDay, formatFull, formatTime } from "@/lib/format";
import { bookAction, cancelAction } from "./actions";

type Notice = { tone: "info" | "warn" | "error"; text: string } | null;

export function Booker({ token, initial }: { token: string; initial: CandidatePage }) {
  const tz = initial.campaign.timeZone;
  const locale = initial.organization.locale;
  const [booking, setBooking] = useState<BookingView | null>(initial.booking);
  const [times, setTimes] = useState<TimeOption[]>(initial.times);
  const [selected, setSelected] = useState<string | null>(null);
  const [alternatives, setAlternatives] = useState<TimeOption[] | null>(null);
  const [notice, setNotice] = useState<Notice>(
    initial.booking?.status === "NeedsReschedule"
      ? { tone: "warn", text: `Votre entrevue du ${formatFull(initial.booking.startsAt, tz, locale)} a dû être déplacée. Choisissez une nouvelle heure.` }
      : null,
  );
  const [pending, startTransition] = useTransition();

  const days = useMemo(() => {
    const map = new Map<string, TimeOption[]>();
    for (const t of times) {
      const k = dayKey(t.startsAt, tz);
      map.set(k, [...(map.get(k) ?? []), t]);
    }
    return [...map.values()];
  }, [times, tz]);

  function book(startsAt: string | null, firstAvailable = false) {
    startTransition(async () => {
      setNotice(null);
      // À 9 h, la limite de débit de l'organisation peut répondre 429 : on réessaie discrètement.
      for (let attempt = 0; attempt < 4; attempt++) {
        const r = await bookAction(token, startsAt, firstAvailable);
        switch (r.kind) {
          case "booked":
            setBooking(r.booking);
            setAlternatives(null);
            setSelected(null);
            return;
          case "taken":
            // Retirer l'heure prise de la liste locale et proposer les plus proches, fraîches de la base.
            setTimes((prev) => prev.filter((t) => t.startsAt !== startsAt));
            setAlternatives(r.alternatives);
            setSelected(null);
            setNotice({ tone: "warn", text: "Quelqu’un vient de prendre la dernière place à cette heure. Voici les plus proches :" });
            return;
          case "full":
            setTimes([]);
            setAlternatives(null);
            setNotice({ tone: "error", text: "Toutes les entrevues sont réservées. L’équipe de recrutement vous contactera." });
            return;
          case "invalid":
            setNotice({ tone: "error", text: "Ce lien n’est plus valide." });
            return;
          case "busy":
            setNotice({ tone: "info", text: "Forte affluence, nouvel essai…" });
            await new Promise((ok) => setTimeout(ok, 800 + Math.random() * 700));
        }
      }
      setNotice({ tone: "error", text: "Le service est très sollicité. Réessayez dans un instant." });
    });
  }

  function cancel() {
    startTransition(async () => {
      // Recharger : la liste des heures doit refléter la place qui vient d'être libérée.
      if (await cancelAction(token)) window.location.reload();
    });
  }

  if (booking?.status === "Confirmed") {
    return (
      <section className="card confirmed" aria-live="polite">
        <p className="eyebrow">{initial.campaign.name}</p>
        <h1>C’est réservé ✓</h1>
        <p className="big">{formatFull(booking.startsAt, tz, locale)}</p>
        {booking.invitationSent ? (
          <p className="notice info">Invitation Teams envoyée à <strong>{initial.email}</strong> ✓</p>
        ) : (
          <p className="notice info">
            Votre place est retenue. L’invitation Teams arrive à <strong>{initial.email}</strong> d’ici quelques instants.
          </p>
        )}
        <p className="muted">Durée : {initial.campaign.durationMinutes} minutes.</p>
        <button className="link" onClick={cancel} disabled={pending}>
          Annuler ou changer d’heure
        </button>
      </section>
    );
  }

  return (
    <section className="card">
      <p className="eyebrow">{initial.campaign.name}</p>
      <h1>Choisissez l’heure de votre entrevue</h1>
      <p className="muted">
        {initial.campaign.durationMinutes} minutes · heure de {tz.split("/")[1]?.replace("_", " ")}
      </p>

      {notice && (
        <p className={`notice ${notice.tone}`} role="status" aria-live="polite">
          {notice.text}
        </p>
      )}

      {alternatives && (
        <div className="alternatives">
          {alternatives.map((t) => (
            <TimeButton key={t.startsAt} t={t} tz={tz} locale={locale} withDay selected={selected === t.startsAt} onSelect={setSelected} />
          ))}
        </div>
      )}

      {times.length > 0 && (
        <div className="first-available">
          <button className="secondary" disabled={pending} onClick={() => book(null, true)}>
            Prendre la première place libre
          </button>
          <span className="muted small">Le plus rapide quand tout le monde réserve en même temps.</span>
        </div>
      )}

      <div className="days">
        {days.map((dayTimes) => (
          <div key={dayTimes[0].startsAt} className="day">
            <h2>{formatDay(dayTimes[0].startsAt, tz, locale)}</h2>
            <div className="times">
              {dayTimes.map((t) => (
                <TimeButton key={t.startsAt} t={t} tz={tz} locale={locale} selected={selected === t.startsAt} onSelect={setSelected} />
              ))}
            </div>
          </div>
        ))}
      </div>

      <div className="actions">
        <button className="primary" disabled={!selected || pending} onClick={() => book(selected)}>
          {pending ? "Réservation…" : selected ? `Réserver ${formatFull(selected, tz, locale)}` : "Choisissez une heure"}
        </button>
      </div>
    </section>
  );
}

function TimeButton(props: {
  t: TimeOption; tz: string; locale: string; selected: boolean; withDay?: boolean; onSelect: (iso: string) => void;
}) {
  const { t, tz, locale, selected, withDay, onSelect } = props;
  return (
    <button className={`time${selected ? " selected" : ""}`} aria-pressed={selected} onClick={() => onSelect(t.startsAt)}>
      <span>{withDay ? formatFull(t.startsAt, tz, locale) : formatTime(t.startsAt, tz, locale)}</span>
      <span className="seats">{t.remaining === 1 ? "1 place" : `${t.remaining} places`}</span>
    </button>
  );
}

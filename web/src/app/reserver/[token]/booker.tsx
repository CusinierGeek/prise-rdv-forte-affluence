"use client";

import { useEffect, useMemo, useState, useTransition } from "react";
import type { BookingView, CandidatePage, TimeOption } from "@/lib/api";
import { dayKey, formatDay, formatFull, formatFullInline, formatTime } from "@/lib/format";
import { bookAction, cancelAction } from "./actions";
import { ALREADY_CHANGED } from "./params";

const LOW_SEATS = 3;

/** Reload with fresh server data, dropping any query parameter unless one is given. */
function reloadPage(query = "") {
  window.location.replace(window.location.pathname + query);
}

type Notice = { tone: "info" | "warn" | "error"; text: string } | null;

export function Booker({ token, initial, alreadyChanged = false }: { token: string; initial: CandidatePage; alreadyChanged?: boolean }) {
  const tz = initial.campaign.timeZone;
  const locale = initial.organization.locale;
  const [booking, setBooking] = useState<BookingView | null>(initial.booking);
  const [times, setTimes] = useState<TimeOption[]>(initial.times);
  const [selected, setSelected] = useState<string | null>(null);
  const [alternatives, setAlternatives] = useState<TimeOption[] | null>(null);
  const [notice, setNotice] = useState<Notice>(
    initial.booking?.status === "NeedsReschedule"
      ? { tone: "warn", text: `Votre entrevue du ${formatFullInline(initial.booking.startsAt, tz, locale)} a dû être déplacée. Choisissez une nouvelle heure.` }
      : alreadyChanged
        ? { tone: "info", text: "Cette réservation avait déjà été annulée ou déplacée. Voici où elle en est." }
        : null,
  );
  const [pending, startTransition] = useTransition();

  // The notice is shown once: drop the parameter so a later manual reload does not repeat it.
  useEffect(() => {
    if (alreadyChanged) window.history.replaceState(null, "", window.location.pathname);
  }, [alreadyChanged]);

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
      // At 9 a.m. the organization's rate limit may answer 429: retry quietly.
      for (let attempt = 0; attempt < 4; attempt++) {
        let r: Awaited<ReturnType<typeof bookAction>>;
        try {
          r = await bookAction(token, startsAt, firstAvailable);
        } catch {
          // API down or 5xx: keep the page and the candidate's choice, say what to do.
          setNotice({ tone: "error", text: "Le serveur de réservation ne répond pas. Votre choix est conservé : réessayez dans un instant." });
          return;
        }
        switch (r.kind) {
          case "booked":
            setBooking(r.booking);
            setNotice(null);
            setAlternatives(null);
            setSelected(null);
            return;
          case "taken":
            // Remove the taken time from the local list and offer the closest ones, fresh from the database.
            setTimes((prev) => prev.filter((t) => t.startsAt !== startsAt));
            setAlternatives(r.alternatives);
            setSelected(null);
            setNotice({ tone: "warn", text: "Quelqu’un vient de prendre la dernière place à cette heure. Voici les plus proches :" });
            return;
          case "full":
            setTimes([]);
            setAlternatives(null);
            setSelected(null);
            setNotice({ tone: "error", text: "Toutes les entrevues sont réservées. Communiquez avec l’équipe de recrutement pour trouver une autre solution." });
            return;
          case "gone": {
            const leftTimes = times.filter((t) => t.startsAt !== startsAt);
            const leftAlternatives = alternatives?.filter((t) => t.startsAt !== startsAt) ?? [];
            setTimes(leftTimes);
            setAlternatives(leftAlternatives.length > 0 ? leftAlternatives : null);
            setSelected(null);
            setNotice(
              leftTimes.length + leftAlternatives.length > 0
                ? { tone: "warn", text: "Cette heure n’est plus offerte. Choisissez-en une autre ci-dessous." }
                : { tone: "error", text: "Toutes les entrevues sont réservées. Communiquez avec l’équipe de recrutement pour trouver une autre solution." },
            );
            return;
          }
          case "invalid":
            setNotice({ tone: "error", text: "Ce lien n’est plus valide." });
            return;
          case "stale":
            // Our view no longer matches the server (a cancel is racing this booking): start from fresh data.
            reloadPage();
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
      setNotice(null);
      // Reload: the list of times must reflect the spot that was just freed.
      // "gone": nothing left to cancel (done in another tab, or moved by Outlook): reloading shows the real state.
      const outcome = await cancelAction(token).catch(() => "error" as const);
      if (outcome === "cancelled") reloadPage();
      // Say why the page changed, or the click would look like it did nothing.
      else if (outcome === "gone") reloadPage(`?${ALREADY_CHANGED}=1`);
      else if (outcome === "invalid") setNotice({ tone: "error", text: "Ce lien n’est plus valide." });
      else setNotice({ tone: "error", text: "L’annulation n’a pas fonctionné. Votre entrevue est toujours réservée ; réessayez dans un instant." });
    });
  }

  if (booking?.status === "Confirmed") {
    return (
      <section className="card confirmed" aria-live="polite">
        <p className="eyebrow">{initial.campaign.name}</p>
        <h1>C’est réservé <span aria-hidden="true">✓</span></h1>
        <p className="big">{formatFull(booking.startsAt, tz, locale)}</p>
        {booking.invitationSent ? (
          <p className="notice info">Invitation Teams envoyée à <strong>{initial.email}</strong></p>
        ) : (
          <p className="notice info">
            Votre place est retenue. L’invitation Teams arrive à <strong>{initial.email}</strong> d’ici quelques instants.
          </p>
        )}
        <p className="muted">Durée : {initial.campaign.durationMinutes} minutes.</p>
        {notice && (
          <p className={`notice ${notice.tone}`} role="status">
            {notice.text}
          </p>
        )}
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
        <button className="primary" aria-busy={pending} disabled={!selected || pending} onClick={() => book(selected)}>
          {pending ? "Réservation…" : selected ? `Réserver ${formatFullInline(selected, tz, locale)}` : "Choisissez une heure"}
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
      {/* The count is a snapshot from page load: only worth showing when it is low. */}
      {t.remaining <= LOW_SEATS && (
        <span className="seats">{t.remaining === 1 ? "Dernière place" : `Plus que ${t.remaining} places`}</span>
      )}
    </button>
  );
}

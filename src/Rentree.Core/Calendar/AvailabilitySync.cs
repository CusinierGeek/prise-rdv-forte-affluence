using Microsoft.EntityFrameworkCore;
using Rentree.Core.Bookings;
using Rentree.Core.Data;
using Rentree.Core.Domain;
using Rentree.Core.Messaging;
using Rentree.Core.Security;
using Rentree.Core.Tenancy;

namespace Rentree.Core.Calendar;

/// <summary>
/// « L'agenda Exchange a le dernier mot. » Notre base est un cache des disponibilités ; Exchange est la vérité.
/// Toujours exécuté dans la session Service Bus de l'intervieweur : jamais en parallèle pour un même calendrier.
///
/// Principe : on ne « rejoue » pas un événement, on <b>recalcule</b> l'état de la fenêtre touchée à partir
/// des faits connus (rencontres Outlook). C'est idempotent : un webhook en double ou la réconciliation
/// donnent le même résultat.
/// </summary>
public sealed class AvailabilitySync(
    RentreeDb db, ITenantContext tenant, TenantCatalog tenants, ICalendarGateway calendar,
    LinkSigner links, AvailabilityQuery availability)
{
    /// <summary>Webhook Graph : un événement a été créé, modifié ou supprimé dans le calendrier.</summary>
    public async Task ApplyChangeAsync(Guid interviewerId, string externalEventId, CancellationToken ct)
    {
        var iv = await db.Interviewers.AsNoTracking().FirstOrDefaultAsync(i => i.Id == interviewerId, ct);
        if (iv is null) return;

        var ev = await calendar.GetEventAsync(iv.Mailbox, externalEventId, ct);

        // 1. Une de NOS entrevues ? On la reconnaît par l'identifiant stocké : si l'intervieweur l'a supprimée,
        //    l'événement n'existe plus et on ne peut plus lire sa propriété étendue.
        var owned = await db.Bookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.CalendarEventId == externalEventId && b.Status == BookingStatus.Confirmed, ct);
        if (owned is not null)
        {
            // L'intervieweur a supprimé l'entrevue dans Outlook : Exchange a déjà envoyé l'annulation au candidat.
            // Il a le dernier mot : la plage est bloquée et la réservation est résolue selon la politique du locataire.
            if (ev is null) await InterviewRemovedFromOutlookAsync(iv, owned, ct);
            return;
        }
        if (ev is not null && CalendarConventions.IsOwn(ev)) return; // écho de notre propre création

        // 2. Une rencontre personnelle : mettre à jour le miroir, puis recalculer les fenêtres avant/après.
        var known = await db.ExternalBusy.FirstOrDefaultAsync(b => b.InterviewerId == iv.Id && b.ExternalEventId == externalEventId, ct);
        var windows = new List<(DateTimeOffset From, DateTimeOffset To)>();
        if (known is not null) windows.Add((known.StartsAt, known.EndsAt));

        if (ev is null)
        {
            if (known is not null) db.ExternalBusy.Remove(known);
        }
        else
        {
            known ??= db.ExternalBusy.Add(new ExternalBusy { TenantId = iv.TenantId, InterviewerId = iv.Id, ExternalEventId = ev.Id }).Entity;
            known.StartsAt = ev.Start;
            known.EndsAt = ev.End;
            windows.Add((ev.Start, ev.End));
        }
        await db.SaveChangesAsync(ct);

        foreach (var (from, to) in windows) await RecomputeAsync(iv, from, to, ct);
    }

    /// <summary>
    /// Relit l'agenda Exchange sur une fenêtre et remet le miroir local à niveau. Sert de filet de sécurité
    /// (webhooks perdus, abonnement expiré) et de vérification juste avant d'envoyer une invitation.
    /// </summary>
    public async Task ReconcileAsync(Guid interviewerId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var iv = await db.Interviewers.AsNoTracking().FirstOrDefaultAsync(i => i.Id == interviewerId, ct);
        if (iv is null) return;

        var remote = (await calendar.ListEventsAsync(iv.Mailbox, from, to, ct))
            .Where(e => !CalendarConventions.IsOwn(e)).ToDictionary(e => e.Id);
        var local = await db.ExternalBusy
            .Where(b => b.InterviewerId == iv.Id && b.StartsAt < to && b.EndsAt > from).ToListAsync(ct);

        foreach (var stale in local.Where(l => !remote.ContainsKey(l.ExternalEventId))) db.ExternalBusy.Remove(stale);
        foreach (var e in remote.Values)
        {
            var row = local.FirstOrDefault(l => l.ExternalEventId == e.Id)
                      ?? db.ExternalBusy.Add(new ExternalBusy { TenantId = iv.TenantId, InterviewerId = iv.Id, ExternalEventId = e.Id }).Entity;
            row.StartsAt = e.Start;
            row.EndsAt = e.End;
        }
        await db.SaveChangesAsync(ct);
        await RecomputeAsync(iv, from, to, ct);
    }

    private async Task RecomputeAsync(Interviewer iv, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var slots = await db.Slots.AsNoTracking()
            .Where(s => s.InterviewerId == iv.Id && s.StartsAt < to && s.EndsAt > from).ToListAsync(ct);
        var busy = await db.ExternalBusy.AsNoTracking()
            .Where(b => b.InterviewerId == iv.Id && b.StartsAt < to && b.EndsAt > from).ToListAsync(ct);

        var touchedCampaigns = new HashSet<Guid>();
        foreach (var slot in slots)
        {
            var shouldBlock = busy.Any(b => b.StartsAt < slot.EndsAt && b.EndsAt > slot.StartsAt);
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            if (shouldBlock)
            {
                // Bloquer d'abord : à partir d'ici, plus aucune réservation ne peut passer sur cette plage.
                var blocked = await db.Slots.Where(s => s.Id == slot.Id && s.Status == SlotStatus.Open)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SlotStatus.Blocked), ct);
                if (blocked == 1) touchedCampaigns.Add(slot.CampaignId);

                // Exchange a le dernier mot : toute réservation confirmée sur une plage occupée est résolue,
                // y compris si la plage était déjà bloquée (vérification avant invitation, réconciliation).
                var bookings = await db.Bookings.AsNoTracking()
                    .Where(b => b.SlotId == slot.Id && b.Status == BookingStatus.Confirmed).ToListAsync(ct);
                foreach (var b in bookings) await ResolveAsync(iv, slot, b, cancelOutlookEvent: true, ct);
            }
            else if (await db.Slots.Where(s => s.Id == slot.Id && s.Status == SlotStatus.Blocked)
                         .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SlotStatus.Open), ct) == 1)
            {
                touchedCampaigns.Add(slot.CampaignId);
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        foreach (var c in touchedCampaigns) await availability.InvalidateAsync(c, ct);
    }

    private async Task InterviewRemovedFromOutlookAsync(Interviewer iv, Booking booking, CancellationToken ct)
    {
        var slot = await db.Slots.AsNoTracking().FirstAsync(s => s.Id == booking.SlotId, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // On ne repropose pas la plage : l'intervieweur vient de dire qu'il ne sera pas là.
        await db.Slots.Where(s => s.Id == slot.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SlotStatus.Blocked), ct);
        await ResolveAsync(iv, slot, booking, cancelOutlookEvent: false, ct); // déjà annulée par Exchange
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await availability.InvalidateAsync(slot.CampaignId, ct);
    }

    /// <summary>
    /// L'entrevue ne tient plus chez cet intervieweur. Selon le locataire : réattribuer à la même heure chez un
    /// collègue libre (nouvelle invitation Teams), sinon demander au candidat de choisir une autre heure.
    /// Toutes les transitions sont conditionnelles : une annulation simultanée du candidat gagne proprement.
    /// </summary>
    private async Task ResolveAsync(Interviewer iv, Slot slot, Booking b, bool cancelOutlookEvent, CancellationToken ct)
    {
        var tenantId = tenant.TenantId!.Value;
        var resolution = (await tenants.GetAsync(tenantId, ct))?.ConflictResolution ?? ConflictResolution.ReassignThenAsk;

        var target = resolution == ConflictResolution.ReassignThenAsk
            ? await SlotClaims.ClaimAsync(db, tenantId, b.CampaignId, slot.StartsAt, firstAvailable: false, excludeInterviewer: iv.Id, ct)
            : null;

        int moved;
        if (target is not null)
        {
            moved = await db.Bookings.Where(x => x.Id == b.Id && x.Status == BookingStatus.Confirmed && x.SlotId == slot.Id)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.SlotId, target.SlotId)
                    .SetProperty(x => x.CalendarEventId, (string?)null)
                    .SetProperty(x => x.CalendarSync, CalendarSyncStatus.Pending), ct);
            if (moved == 0)
            {
                await Release(target.SlotId, ct); // annulée entre-temps : rendre la place prise pour rien
                return;
            }
            if (!cancelOutlookEvent)
            {
                // L'ancienne entrevue n'existe plus (supprimée dans Outlook) : on peut inviter tout de suite.
                db.Outbox.Add(Outbox.Message(tenantId, MessageTypes.CreateCalendarEvent,
                    SessionKeys.Interviewer(tenantId, target.InterviewerId), new CreateCalendarEvent(b.Id, target.SlotId)));
            }
        }
        else
        {
            moved = await db.Bookings.Where(x => x.Id == b.Id && x.Status == BookingStatus.Confirmed && x.SlotId == slot.Id)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.Status, BookingStatus.NeedsReschedule)
                    .SetProperty(x => x.CalendarEventId, (string?)null)
                    .SetProperty(x => x.CalendarSync, CalendarSyncStatus.Removed), ct);
            if (moved == 0) return;

            var link = links.Create(new CandidateLink(tenantId, b.CampaignId, b.CandidateId, b.CandidateEmail, DateTimeOffset.UtcNow.AddDays(14)));
            db.Outbox.Add(Outbox.Message(tenantId, MessageTypes.Notify, SessionKeys.Notification(tenantId, b.CandidateEmail),
                new Notify(b.CandidateEmail, "entrevue-a-replanifier", new() { ["startsAt"] = slot.StartsAt.ToString("O"), ["token"] = link })));
        }

        await Release(slot.Id, ct);
        if (cancelOutlookEvent)
        {
            // Même session que la création : passe toujours après elle. L'identifiant peut être inconnu
            // (création en cours ou réponse perdue) : le gestionnaire retrouvera l'entrevue par sa clé.
            // Réattribution : la nouvelle invitation sera mise en file par l'annulation, une fois celle-ci faite.
            db.Outbox.Add(Outbox.Message(tenantId, MessageTypes.RemoveCalendarEvent,
                SessionKeys.Interviewer(tenantId, iv.Id), new RemoveCalendarEvent(b.Id, iv.Mailbox, b.CalendarEventId, target?.SlotId)));
        }
    }

    private Task<int> Release(Guid slotId, CancellationToken ct) =>
        db.Slots.Where(s => s.Id == slotId && s.BookedCount > 0)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.BookedCount, s => s.BookedCount - 1), ct);
}

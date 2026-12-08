using Microsoft.EntityFrameworkCore;
using Npgsql;
using Rentree.Core.Data;
using Rentree.Core.Domain;
using Rentree.Core.Messaging;
using Rentree.Core.Security;
using Rentree.Core.Tenancy;

namespace Rentree.Core.Bookings;

public enum BookingOutcome { Booked, AlreadyBooked, SlotTaken, NotFound }

/// <param name="InvitationSent">L'entrevue (et son invitation Teams) existe dans l'agenda Exchange de l'intervieweur.</param>
public sealed record BookingView(Guid Id, Guid SlotId, DateTimeOffset StartsAt, DateTimeOffset EndsAt, BookingStatus Status, bool InvitationSent = false);

public sealed record BookingResult(BookingOutcome Outcome, BookingView? Booking, IReadOnlyList<TimeOption> Alternatives);

/// <summary>
/// Le cœur du problème. Aucun verrou distribué, aucune file d'attente devant la base : une seule instruction SQL,
/// dans une transaction courte, qui choisit ET réserve une plage libre à l'heure demandée (voir <see cref="SlotClaims"/>).
///
///   UPDATE "Slots" SET "BookedCount" = "BookedCount" + 1
///   WHERE "Id" = (SELECT "Id" FROM "Slots" WHERE … "StartsAt" = @heure AND "Status" = 0 AND "BookedCount" &lt; "Capacity"
///                 ORDER BY … LIMIT 1 FOR NO KEY UPDATE SKIP LOCKED)
///   RETURNING …
///
/// SKIP LOCKED : cent candidats qui visent 9 h 00 ne font pas la queue derrière la même ligne ; chacun prend la
/// prochaine plage non verrouillée (un autre intervieweur, même heure). Aucune attente de verrou, donc aucun
/// interblocage possible. La contrainte CHECK reste la dernière ligne de défense contre toute surréservation.
/// </summary>
public sealed class BookingService(
    RentreeDb db, ITenantContext tenant, AvailabilityQuery availability, OutboxSignal outboxSignal)
{
    /// <summary>Le candidat choisit une heure précise.</summary>
    public Task<BookingResult> BookAsync(CandidateLink link, DateTimeOffset startsAt, CancellationToken ct) =>
        BookCoreAsync(link, startsAt.ToUniversalTime(), firstAvailable: false, ct);

    /// <summary>
    /// « Prendre la première place libre » à partir d'une heure donnée : aucun conflit possible tant qu'il reste
    /// une place dans la campagne. C'est la sortie de secours qui vide la foule à 9 h.
    /// </summary>
    public Task<BookingResult> BookFirstAvailableAsync(CandidateLink link, DateTimeOffset notBefore, CancellationToken ct) =>
        BookCoreAsync(link, notBefore.ToUniversalTime(), firstAvailable: true, ct);

    private async Task<BookingResult> BookCoreAsync(CandidateLink link, DateTimeOffset startsAt, bool firstAvailable, CancellationToken ct)
    {
        tenant.Set(link.TenantId);
        for (var round = 0; ; round++)
        {
            try
            {
                return await TryBookAsync(link, startsAt, firstAvailable, ct);
            }
            catch (Exception ex) when (round < 2 && IsDeadlock(ex))
            {
                // PostgreSQL a déjà annulé la transaction victime : la rejouer est sans danger (rien n'a été validé).
                db.ChangeTracker.Clear();
            }
        }
    }

    private static bool IsDeadlock(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected }) return true;
        return false;
    }

    private async Task<BookingResult> TryBookAsync(CandidateLink link, DateTimeOffset startsAt, bool firstAvailable, CancellationToken ct)
    {

        // Double-clic, onglet rouvert, nouvel essai réseau : on renvoie la réservation existante.
        var current = await CurrentAsync(link, ct);
        if (current is { Status: BookingStatus.Confirmed }) return new(BookingOutcome.AlreadyBooked, current, []);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var claimed = await SlotClaims.ClaimAsync(db, link.TenantId, link.CampaignId, startsAt, firstAvailable, excludeInterviewer: null, ct);

        if (claimed is null)
        {
            await tx.RollbackAsync(ct);
            var exists = await db.Slots.AnyAsync(s => s.CampaignId == link.CampaignId && (firstAvailable || s.StartsAt == startsAt), ct);
            return exists
                ? new(BookingOutcome.SlotTaken, null, await availability.AlternativesAsync(link.CampaignId, startsAt, 6, ct))
                : new(BookingOutcome.NotFound, null, []);
        }

        var booking = new Booking
        {
            TenantId = link.TenantId,
            CampaignId = link.CampaignId,
            SlotId = claimed.SlotId,
            CandidateId = link.CandidateId,
            CandidateEmail = link.Email,
        };
        db.Bookings.Add(booking);

        // Les effets externes partent après la validation, via l'outbox (même transaction, donc jamais perdus).
        db.Outbox.Add(Outbox.Message(link.TenantId, MessageTypes.CreateCalendarEvent,
            SessionKeys.Interviewer(link.TenantId, claimed.InterviewerId), new CreateCalendarEvent(booking.Id, claimed.SlotId)));
        db.Outbox.Add(Outbox.Message(link.TenantId, MessageTypes.Notify,
            SessionKeys.Notification(link.TenantId, link.Email),
            // Accusé de réception immédiat (« place retenue »), PAS une invitation : l'invitation Teams, unique,
            // c'est Exchange qui l'envoie quand l'entrevue est créée dans l'agenda de l'intervieweur.
            new Notify(link.Email, "place-retenue", new() { ["startsAt"] = claimed.StartsAt.ToString("O") })));

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Deux requêtes du même candidat en parallèle : l'index unique partiel tranche.
            // Le rollback annule aussi l'incrément du compteur de la plage.
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            return new(BookingOutcome.AlreadyBooked, await CurrentAsync(link, ct), []);
        }

        outboxSignal.Notify();
        await availability.InvalidateAsync(link.CampaignId, ct);
        return new(BookingOutcome.Booked,
            new BookingView(booking.Id, claimed.SlotId, claimed.StartsAt, claimed.EndsAt, BookingStatus.Confirmed), []);
    }

    public async Task<bool> CancelAsync(CandidateLink link, CancellationToken ct)
    {
        tenant.Set(link.TenantId);
        var booking = await db.Bookings.AsNoTracking()
            .Where(b => b.CampaignId == link.CampaignId && b.CandidateId == link.CandidateId && b.Status == BookingStatus.Confirmed)
            .Select(b => new { b.Id, b.SlotId, b.Slot!.InterviewerId, b.Slot.Interviewer!.Mailbox, b.CalendarEventId })
            .FirstOrDefaultAsync(ct);
        if (booking is null) return false;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Transition conditionnelle : deux annulations simultanées ne décrémentent la plage qu'une fois.
        var cancelled = await db.Bookings
            .Where(b => b.Id == booking.Id && b.Status == BookingStatus.Confirmed)
            .ExecuteUpdateAsync(u => u.SetProperty(b => b.Status, BookingStatus.Cancelled), ct);
        if (cancelled == 0) return false;

        await db.Slots.Where(s => s.Id == booking.SlotId && s.BookedCount > 0)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.BookedCount, s => s.BookedCount - 1), ct);
        db.Outbox.Add(Outbox.Message(link.TenantId, MessageTypes.RemoveCalendarEvent,
            SessionKeys.Interviewer(link.TenantId, booking.InterviewerId), new RemoveCalendarEvent(booking.Id, booking.Mailbox, booking.CalendarEventId)));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        outboxSignal.Notify();
        await availability.InvalidateAsync(link.CampaignId, ct);
        return true;
    }

    /// <summary>La réservation confirmée du candidat, sinon la plus récente qui demande un nouveau choix.</summary>
    public Task<BookingView?> CurrentAsync(CandidateLink link, CancellationToken ct) =>
        db.Bookings.AsNoTracking()
            .Where(b => b.CampaignId == link.CampaignId && b.CandidateId == link.CandidateId && b.Status != BookingStatus.Cancelled)
            .OrderBy(b => b.Status).ThenByDescending(b => b.CreatedAt)
            .Select(b => new BookingView(b.Id, b.SlotId, b.Slot!.StartsAt, b.Slot.EndsAt, b.Status, b.CalendarSync == CalendarSyncStatus.Synced))
            .FirstOrDefaultAsync(ct);
}

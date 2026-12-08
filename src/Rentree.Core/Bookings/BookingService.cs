using Microsoft.EntityFrameworkCore;
using Npgsql;
using Rentree.Core.Data;
using Rentree.Core.Domain;
using Rentree.Core.Messaging;
using Rentree.Core.Security;
using Rentree.Core.Tenancy;

namespace Rentree.Core.Bookings;

public enum BookingOutcome { Booked, AlreadyBooked, SlotTaken, NotFound }

/// <param name="InvitationSent">The interview (and its Teams invitation) exists in the interviewer's Exchange calendar.</param>
public sealed record BookingView(Guid Id, Guid SlotId, DateTimeOffset StartsAt, DateTimeOffset EndsAt, BookingStatus Status, bool InvitationSent = false);

public sealed record BookingResult(BookingOutcome Outcome, BookingView? Booking, IReadOnlyList<TimeOption> Alternatives);

/// <summary>
/// The heart of the problem. No distributed lock, no queue in front of the database: a single SQL statement,
/// in a short transaction, that picks AND books a free slot at the requested time (see <see cref="SlotClaims"/>).
///
///   UPDATE "Slots" SET "BookedCount" = "BookedCount" + 1
///   WHERE "Id" = (SELECT "Id" FROM "Slots" WHERE … "StartsAt" = @time AND "Status" = 0 AND "BookedCount" &lt; "Capacity"
///                 ORDER BY … LIMIT 1 FOR NO KEY UPDATE SKIP LOCKED)
///   RETURNING …
///
/// SKIP LOCKED: a hundred candidates aiming at 9:00 do not queue behind the same row; each one takes the
/// next unlocked slot (another interviewer, same time). No lock waits, hence no possible deadlock.
/// The CHECK constraint remains the last line of defense against any overbooking.
/// </summary>
public sealed class BookingService(
    RentreeDb db, ITenantContext tenant, AvailabilityQuery availability, OutboxSignal outboxSignal)
{
    /// <summary>The candidate picks a specific time.</summary>
    public Task<BookingResult> BookAsync(CandidateLink link, DateTimeOffset startsAt, CancellationToken ct) =>
        BookCoreAsync(link, startsAt.ToUniversalTime(), firstAvailable: false, ct);

    /// <summary>
    /// "Take the first free spot" from a given time: no conflict is possible while the campaign still has
    /// a spot left. It is the escape hatch that drains the crowd at 9 a.m.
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
                // PostgreSQL already rolled back the victim transaction: replaying it is safe (nothing was committed).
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

        // Double click, reopened tab, network retry: return the existing booking.
        var current = await CurrentAsync(link, ct);
        if (current is { Status: BookingStatus.Confirmed }) return new(BookingOutcome.AlreadyBooked, current, []);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var claimed = await SlotClaims.ClaimAsync(db, link.TenantId, link.CampaignId, startsAt, firstAvailable, excludeInterviewer: null, ct);

        if (claimed is null)
        {
            await tx.RollbackAsync(ct);
            // A time already past no longer exists for the candidate: NotFound, not "taken".
            var exists = await db.Slots.AnyAsync(s => s.CampaignId == link.CampaignId && s.StartsAt > DateTimeOffset.UtcNow
                && (firstAvailable || s.StartsAt == startsAt), ct);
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

        // External side effects go out after commit, via the outbox (same transaction, so never lost).
        db.Outbox.Add(Outbox.Message(link.TenantId, MessageTypes.CreateCalendarEvent,
            SessionKeys.Interviewer(link.TenantId, claimed.InterviewerId), new CreateCalendarEvent(booking.Id, claimed.SlotId)));
        db.Outbox.Add(Outbox.Message(link.TenantId, MessageTypes.Notify,
            SessionKeys.Notification(link.TenantId, link.Email),
            // Immediate acknowledgment ("spot held"), NOT an invitation: the single Teams invitation
            // is sent by Exchange when the interview is created in the interviewer's calendar.
            new Notify(link.Email, "spot-held", new() { ["startsAt"] = claimed.StartsAt.ToString("O") })));

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Two concurrent requests from the same candidate: the partial unique index decides.
            // The rollback also undoes the slot counter increment.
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
        // An Outlook conflict may move the booking to another slot between the read and the update: retry on fresh data.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var outcome = await TryCancelAsync(link, ct);
            if (outcome is not null) return outcome.Value;
            db.ChangeTracker.Clear();
        }
        return false;
    }

    /// <returns>null when the booking moved to another slot meanwhile (the caller retries).</returns>
    private async Task<bool?> TryCancelAsync(CandidateLink link, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking()
            .Where(b => b.CampaignId == link.CampaignId && b.CandidateId == link.CandidateId && b.Status == BookingStatus.Confirmed)
            .Select(b => new { b.Id, b.SlotId, b.Slot!.InterviewerId, b.Slot.Interviewer!.Mailbox, b.CalendarEventId })
            .FirstOrDefaultAsync(ct);
        if (booking is null) return false;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Conditional transition: two simultaneous cancellations decrement the slot only once. Checking SlotId too
        // means we decrement the slot the booking is actually on, and cancel at the interviewer who actually has it.
        var cancelled = await db.Bookings
            .Where(b => b.Id == booking.Id && b.Status == BookingStatus.Confirmed && b.SlotId == booking.SlotId)
            .ExecuteUpdateAsync(u => u.SetProperty(b => b.Status, BookingStatus.Cancelled), ct);
        if (cancelled == 0)
        {
            await tx.RollbackAsync(ct);
            // Still confirmed: it was moved, retry. Otherwise someone else cancelled it first.
            var stillConfirmed = await db.Bookings.AnyAsync(b => b.Id == booking.Id && b.Status == BookingStatus.Confirmed, ct);
            return stillConfirmed ? null : false;
        }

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

    /// <summary>The candidate's confirmed booking, otherwise the most recent one that needs a new choice.</summary>
    public Task<BookingView?> CurrentAsync(CandidateLink link, CancellationToken ct) =>
        db.Bookings.AsNoTracking()
            .Where(b => b.CampaignId == link.CampaignId && b.CandidateId == link.CandidateId && b.Status != BookingStatus.Cancelled)
            .OrderBy(b => b.Status).ThenByDescending(b => b.CreatedAt)
            .Select(b => new BookingView(b.Id, b.SlotId, b.Slot!.StartsAt, b.Slot.EndsAt, b.Status, b.CalendarSync == CalendarSyncStatus.Synced))
            .FirstOrDefaultAsync(ct);
}

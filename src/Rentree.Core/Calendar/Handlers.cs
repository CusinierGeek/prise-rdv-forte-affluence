using Microsoft.EntityFrameworkCore;
using Rentree.Core.Data;
using Rentree.Core.Domain;
using Rentree.Core.Messaging;

namespace Rentree.Core.Calendar;

/// <summary>
/// Creates the Teams interview in the interviewer's calendar; this is what sends THE invitation to the candidate.
/// "Goes out only once", despite at-least-once delivery, retries and lost responses:
///   1. stale message (booking cancelled, moved or reassigned since) → ignored;
///   2. first look up the interview by its key (extended property): a previous attempt may have succeeded
///      at Exchange without us receiving the response;
///   3. Exchange has the last word: recheck the calendar right before inviting;
///   4. create (plus transactionId, as a second safeguard on the Graph side).
/// </summary>
public sealed class CreateCalendarEventHandler(RentreeDb db, ICalendarGateway calendar, AvailabilitySync sync) : IMessageHandler
{
    public string Type => MessageTypes.CreateCalendarEvent;

    public async Task HandleAsync(Envelope message, CancellationToken ct)
    {
        var msg = Outbox.Read<CreateCalendarEvent>(message);
        var b = await db.Bookings.AsNoTracking()
            .Where(x => x.Id == msg.BookingId)
            .Select(x => new { x.Status, x.SlotId, x.CalendarSync, x.CandidateEmail, x.Slot!.StartsAt, x.Slot.EndsAt, x.Slot.InterviewerId, x.Slot.Interviewer!.Mailbox })
            .FirstOrDefaultAsync(ct);
        if (b is null || b.Status != BookingStatus.Confirmed || b.SlotId != msg.SlotId || b.CalendarSync != CalendarSyncStatus.Pending) return;

        var key = CalendarConventions.BookingKey(msg.BookingId);
        var interview = await calendar.FindInterviewAsync(b.Mailbox, key, ct);
        if (interview is null)
        {
            var busy = (await calendar.ListEventsAsync(b.Mailbox, b.StartsAt, b.EndsAt, ct)).Any(e => !CalendarConventions.IsOwn(e));
            if (busy)
            {
                // The interviewer became unavailable before the webhook even reached us:
                // send nothing, block the slot and resolve the booking (reassignment or rescheduling).
                await sync.ReconcileAsync(b.InterviewerId, b.StartsAt, b.EndsAt, ct);
                return;
            }
            // May throw RetryLaterException (429 → rescheduled) or a timeout (→ retry, which will go through step 2).
            interview = await calendar.CreateInterviewAsync(b.Mailbox,
                new NewInterview(b.StartsAt, b.EndsAt, "Entrevue — rentrée", b.CandidateEmail, key), ct);
        }

        await db.Bookings.Where(x => x.Id == msg.BookingId && x.SlotId == msg.SlotId).ExecuteUpdateAsync(u => u
            .SetProperty(x => x.CalendarEventId, interview.Id)
            .SetProperty(x => x.CalendarSync, CalendarSyncStatus.Synced), ct);
    }
}

/// <summary>
/// Cancels the interview in Outlook (Exchange sends the cancellation to the candidate). Same session as the creation:
/// always runs after it, so no orphaned interview.
/// </summary>
public sealed class RemoveCalendarEventHandler(RentreeDb db, ICalendarGateway calendar, OutboxSignal signal) : IMessageHandler
{
    public string Type => MessageTypes.RemoveCalendarEvent;

    public async Task HandleAsync(Envelope message, CancellationToken ct)
    {
        var msg = Outbox.Read<RemoveCalendarEvent>(message);
        var eventId = msg.EventId
            ?? (await calendar.FindInterviewAsync(msg.Mailbox, CalendarConventions.BookingKey(msg.BookingId), ct))?.Id;

        if (eventId is not null)
        {
            await calendar.CancelInterviewAsync(msg.Mailbox, eventId, ct); // idempotent: 404 = already cancelled
            await db.Bookings.Where(x => x.Id == msg.BookingId && x.CalendarEventId == eventId).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.CalendarEventId, (string?)null)
                .SetProperty(x => x.CalendarSync, CalendarSyncStatus.Removed), ct);
        }

        // Reassignment: the old invitation is cancelled, the new one can go out (new interviewer's session).
        // Replaying this message is safe: creation is itself idempotent.
        if (msg.ThenInviteSlotId is { } next)
        {
            var interviewerId = await db.Slots.Where(s => s.Id == next).Select(s => s.InterviewerId).FirstAsync(ct);
            db.Outbox.Add(Outbox.Message(message.TenantId, MessageTypes.CreateCalendarEvent,
                SessionKeys.Interviewer(message.TenantId, interviewerId), new CreateCalendarEvent(msg.BookingId, next)));
            await db.SaveChangesAsync(ct);
            signal.Notify();
        }
    }
}

public sealed class CalendarChangedHandler(AvailabilitySync sync) : IMessageHandler
{
    public string Type => MessageTypes.CalendarChanged;

    public Task HandleAsync(Envelope message, CancellationToken ct)
    {
        var change = Outbox.Read<CalendarChanged>(message);
        return sync.ApplyChangeAsync(change.InterviewerId, change.ExternalEventId, ct);
    }
}

public sealed record ReconcileCalendar(Guid InterviewerId, DateTimeOffset From, DateTimeOffset To);

public sealed class ReconcileCalendarHandler(AvailabilitySync sync) : IMessageHandler
{
    public const string MessageType = "calendar.reconcile";
    public string Type => MessageType;

    public Task HandleAsync(Envelope message, CancellationToken ct)
    {
        var r = Outbox.Read<ReconcileCalendar>(message);
        return sync.ReconcileAsync(r.InterviewerId, r.From, r.To, ct);
    }
}

public sealed class NotifyHandler(INotifier notifier) : IMessageHandler
{
    public string Type => MessageTypes.Notify;

    public Task HandleAsync(Envelope message, CancellationToken ct) =>
        notifier.SendAsync(message.TenantId, Outbox.Read<Notify>(message), ct);
}

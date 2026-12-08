using Microsoft.EntityFrameworkCore;
using Rentree.Core.Data;
using Rentree.Core.Domain;
using Rentree.Core.Messaging;

namespace Rentree.Core.Calendar;

/// <summary>
/// Crée l'entrevue Teams dans l'agenda de l'intervieweur ; c'est ce qui envoie L'invitation au candidat.
/// « Ne part qu'une fois », malgré la livraison au moins une fois, les nouveaux essais et les réponses perdues :
///   1. message périmé (réservation annulée, déplacée ou réattribuée depuis) → ignoré ;
///   2. chercher d'abord l'entrevue par sa clé (propriété étendue) : une tentative précédente a peut-être abouti
///      chez Exchange sans qu'on reçoive la réponse ;
///   3. Exchange a le dernier mot : revérifier l'agenda juste avant d'inviter ;
///   4. créer (transactionId en plus, comme second garde-fou côté Graph).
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
                // L'intervieweur s'est rendu indisponible avant même que le webhook nous parvienne :
                // on n'envoie rien, on bloque la plage et on résout la réservation (réattribution ou replanification).
                await sync.ReconcileAsync(b.InterviewerId, b.StartsAt, b.EndsAt, ct);
                return;
            }
            // Peut lever RetryLaterException (429 → replanifié) ou un délai dépassé (→ nouvel essai, qui passera par l'étape 2).
            interview = await calendar.CreateInterviewAsync(b.Mailbox,
                new NewInterview(b.StartsAt, b.EndsAt, "Entrevue — rentrée", b.CandidateEmail, key), ct);
        }

        await db.Bookings.Where(x => x.Id == msg.BookingId && x.SlotId == msg.SlotId).ExecuteUpdateAsync(u => u
            .SetProperty(x => x.CalendarEventId, interview.Id)
            .SetProperty(x => x.CalendarSync, CalendarSyncStatus.Synced), ct);
    }
}

/// <summary>
/// Annule l'entrevue dans Outlook (Exchange envoie l'annulation au candidat). Même session que la création :
/// s'exécute toujours après elle, donc pas d'entrevue orpheline.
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
            await calendar.CancelInterviewAsync(msg.Mailbox, eventId, ct); // idempotent : 404 = déjà annulée
            await db.Bookings.Where(x => x.Id == msg.BookingId && x.CalendarEventId == eventId).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.CalendarEventId, (string?)null)
                .SetProperty(x => x.CalendarSync, CalendarSyncStatus.Removed), ct);
        }

        // Réattribution : l'ancienne invitation est annulée, la nouvelle peut partir (session du nouvel intervieweur).
        // Rejouer ce message est sans danger : la création est elle-même idempotente.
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

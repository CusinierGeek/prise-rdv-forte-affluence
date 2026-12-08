using System.Text.Json;
using Rentree.Core.Domain;

namespace Rentree.Core.Messaging;

/// <summary>Envelope carried by the bus. <see cref="SessionKey"/> guarantees per-key ordering and serialization.</summary>
public sealed record Envelope(Guid MessageId, string Type, Guid TenantId, string SessionKey, string Payload, int Attempt = 0);

public static class MessageTypes
{
    public const string CreateCalendarEvent = "calendar.create-event";
    public const string RemoveCalendarEvent = "calendar.remove-event";
    public const string CalendarChanged = "calendar.changed";
    public const string Notify = "notify";
}

/// <summary>SlotId: the intended assignment. If the booking was reassigned since, the message is stale and ignored.</summary>
public sealed record CreateCalendarEvent(Guid BookingId, Guid SlotId);
/// <summary>
/// Explicit: after a reassignment, the booking no longer points to this mailbox or event.
/// ThenInviteSlotId: reassignment. The new invitation is enqueued only AFTER the old one is cancelled,
/// so the candidate never holds two valid invitations at the same time.
/// </summary>
public sealed record RemoveCalendarEvent(Guid BookingId, string Mailbox, string? EventId, Guid? ThenInviteSlotId = null);
public sealed record CalendarChanged(Guid InterviewerId, string ExternalEventId, string ChangeType);
public sealed record Notify(string To, string Template, Dictionary<string, string> Data);

public static class SessionKeys
{
    /// <summary>Everything touching an interviewer's calendar goes through the same session, hence sequentially.</summary>
    public static string Interviewer(Guid tenantId, Guid interviewerId) => $"{tenantId:N}:iv:{interviewerId:N}";
    public static string Notification(Guid tenantId, string recipient) => $"{tenantId:N}:mail:{recipient}";
}

public static class Outbox
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static OutboxMessage Message<T>(Guid tenantId, string type, string sessionKey, T payload) => new()
    {
        TenantId = tenantId,
        Type = type,
        SessionKey = sessionKey,
        Payload = JsonSerializer.Serialize(payload, Json),
    };

    public static T Read<T>(Envelope e) => JsonSerializer.Deserialize<T>(e.Payload, Json)
        ?? throw new InvalidOperationException($"Charge utile invalide pour {e.Type}.");
}

/// <summary>The external service asks us to wait (e.g. HTTP 429 from Microsoft Graph with Retry-After).</summary>
public sealed class RetryLaterException(TimeSpan delay, string reason) : Exception(reason)
{
    public TimeSpan Delay { get; } = delay;
}

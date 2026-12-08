using System.Text.Json;
using Rentree.Core.Domain;

namespace Rentree.Core.Messaging;

/// <summary>Enveloppe transportée par le bus. <see cref="SessionKey"/> garantit l'ordre et la sérialisation par clé.</summary>
public sealed record Envelope(Guid MessageId, string Type, Guid TenantId, string SessionKey, string Payload, int Attempt = 0);

public static class MessageTypes
{
    public const string CreateCalendarEvent = "calendar.create-event";
    public const string RemoveCalendarEvent = "calendar.remove-event";
    public const string CalendarChanged = "calendar.changed";
    public const string Notify = "notify";
}

/// <summary>SlotId : l'attribution visée. Si la réservation a été réattribuée depuis, le message est périmé et ignoré.</summary>
public sealed record CreateCalendarEvent(Guid BookingId, Guid SlotId);
/// <summary>
/// Explicite : après une réattribution, la réservation ne pointe plus vers cette boîte ni cet événement.
/// ThenInviteSlotId : réattribution. La nouvelle invitation n'est mise en file qu'APRÈS l'annulation de
/// l'ancienne, pour que le candidat n'ait jamais deux invitations valides en même temps.
/// </summary>
public sealed record RemoveCalendarEvent(Guid BookingId, string Mailbox, string? EventId, Guid? ThenInviteSlotId = null);
public sealed record CalendarChanged(Guid InterviewerId, string ExternalEventId, string ChangeType);
public sealed record Notify(string To, string Template, Dictionary<string, string> Data);

public static class SessionKeys
{
    /// <summary>Tout ce qui touche le calendrier d'un intervieweur passe par la même session, donc en série.</summary>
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

/// <summary>Le service externe demande d'attendre (ex. HTTP 429 de Microsoft Graph avec Retry-After).</summary>
public sealed class RetryLaterException(TimeSpan delay, string reason) : Exception(reason)
{
    public TimeSpan Delay { get; } = delay;
}

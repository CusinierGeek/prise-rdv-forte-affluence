namespace Rentree.Core.Calendar;

/// <param name="BookingKey">
/// Propriété étendue (singleValueExtendedProperties) posée par la plateforme sur ses propres entrevues.
/// Elle est filtrable dans Graph : c'est elle qui permet de retrouver une entrevue créée « à l'aveugle »
/// (la requête a abouti chez Exchange mais la réponse s'est perdue).
/// </param>
/// <param name="JoinUrl">Lien de la réunion Teams, généré par Exchange (isOnlineMeeting + teamsForBusiness).</param>
public sealed record CalendarEvent(
    string Id, string Mailbox, DateTimeOffset Start, DateTimeOffset End, string Subject, string? BookingKey, string? JoinUrl);

/// <summary>Une entrevue avec réunion Teams. L'organisateur est l'intervieweur ; le candidat est participant.</summary>
public sealed record NewInterview(DateTimeOffset Start, DateTimeOffset End, string Subject, string CandidateEmail, string BookingKey);

/// <summary>
/// Ce dont le domaine a besoin d'Exchange Online. En production : Microsoft Graph.
/// C'est Exchange qui envoie l'invitation Teams au candidat quand l'événement est créé avec un participant :
/// « l'invitation ne part qu'une fois » veut donc dire « l'événement n'est créé qu'une fois ».
/// </summary>
public interface ICalendarGateway
{
    /// <summary>POST /users/{boîte}/events (isOnlineMeeting, transactionId, propriété étendue). Envoie l'invitation.</summary>
    /// <exception cref="Messaging.RetryLaterException">HTTP 429 + Retry-After.</exception>
    Task<CalendarEvent> CreateInterviewAsync(string mailbox, NewInterview interview, CancellationToken ct);

    /// <summary>GET /users/{boîte}/events?$filter=singleValueExtendedProperties/any(ep: ep/id eq '…' and ep/value eq '{clé}')</summary>
    Task<CalendarEvent?> FindInterviewAsync(string mailbox, string bookingKey, CancellationToken ct);

    /// <summary>POST /users/{boîte}/events/{id}/cancel : Exchange envoie l'annulation au candidat. 404 = déjà fait.</summary>
    Task CancelInterviewAsync(string mailbox, string eventId, CancellationToken ct);

    Task<CalendarEvent?> GetEventAsync(string mailbox, string eventId, CancellationToken ct);

    /// <summary>GET /users/{boîte}/calendarView : ce qu'Exchange considère comme occupé (il a le dernier mot).</summary>
    Task<IReadOnlyList<CalendarEvent>> ListEventsAsync(string mailbox, DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

public static class CalendarConventions
{
    public static string BookingKey(Guid bookingId) => $"rentree:{bookingId:N}";
    public static bool IsOwn(CalendarEvent e) => e.BookingKey is not null;
    public static bool Overlaps(CalendarEvent e, DateTimeOffset start, DateTimeOffset end) => e.Start < end && e.End > start;
}

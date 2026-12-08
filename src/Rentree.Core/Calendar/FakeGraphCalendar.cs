using System.Collections.Concurrent;
using Rentree.Core.Messaging;

namespace Rentree.Core.Calendar;

/// <summary>
/// Simulateur d'Exchange Online / Microsoft Graph, fidèle sur ce qui casse en vrai :
/// latence, limitation 429 par boîte aux lettres, et <b>échec ambigu</b> (l'événement est créé et
/// l'invitation Teams part, mais la réponse HTTP se perd : l'appelant ne sait pas si ça a marché).
/// Il compte les invitations et annulations « envoyées » pour prouver qu'il n'y a pas de doublon.
/// </summary>
public sealed class FakeGraphCalendar(FakeGraphOptions? options = null) : ICalendarGateway
{
    private readonly FakeGraphOptions _o = options ?? new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, CalendarEvent>> _mailboxes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _writes = new(StringComparer.OrdinalIgnoreCase);
    private long _throttled, _invitations, _cancellations, _ambiguous, _duplicates;

    public long ThrottledCount => Interlocked.Read(ref _throttled);
    public long InvitationsSent => Interlocked.Read(ref _invitations);
    public long CancellationsSent => Interlocked.Read(ref _cancellations);
    public long AmbiguousFailures => Interlocked.Read(ref _ambiguous);
    /// <summary>
    /// Invitations envoyées alors qu'une autre, pour la même réservation, était encore valide (non annulée).
    /// Doit toujours valoir 0. Une réattribution (annulation puis nouvelle invitation) n'en est pas une.
    /// </summary>
    public long DuplicateInvitations => Interlocked.Read(ref _duplicates);

    public async Task<CalendarEvent> CreateInterviewAsync(string mailbox, NewInterview i, CancellationToken ct)
    {
        await Latency(ct);
        Throttle(mailbox);
        var e = new CalendarEvent($"AAMk{Guid.NewGuid():N}", mailbox, i.Start, i.End, i.Subject, i.BookingKey,
            $"https://teams.microsoft.com/l/meetup-join/{Guid.NewGuid():N}");
        if (_mailboxes.Values.Any(m => m.Values.Any(x => x.BookingKey == i.BookingKey))) Interlocked.Increment(ref _duplicates);
        Mailbox(mailbox)[e.Id] = e;
        Interlocked.Increment(ref _invitations);

        if (_o.AmbiguousFailureRate > 0 && Random.Shared.NextDouble() < _o.AmbiguousFailureRate)
        {
            Interlocked.Increment(ref _ambiguous);
            throw new TimeoutException("Graph : délai dépassé (l'événement a pourtant été créé).");
        }
        return e;
    }

    public async Task<CalendarEvent?> FindInterviewAsync(string mailbox, string bookingKey, CancellationToken ct)
    {
        await Latency(ct);
        return Mailbox(mailbox).Values.FirstOrDefault(e => e.BookingKey == bookingKey);
    }

    public async Task CancelInterviewAsync(string mailbox, string eventId, CancellationToken ct)
    {
        await Latency(ct);
        Throttle(mailbox);
        if (Mailbox(mailbox).TryRemove(eventId, out _)) Interlocked.Increment(ref _cancellations);
    }

    public async Task<CalendarEvent?> GetEventAsync(string mailbox, string eventId, CancellationToken ct)
    {
        await Latency(ct);
        return Mailbox(mailbox).GetValueOrDefault(eventId);
    }

    public async Task<IReadOnlyList<CalendarEvent>> ListEventsAsync(string mailbox, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        await Latency(ct);
        return Mailbox(mailbox).Values.Where(e => CalendarConventions.Overlaps(e, from, to)).OrderBy(e => e.Start).ToList();
    }

    // --- Ce que fait l'intervieweur directement dans Outlook (hors plateforme) ---

    public CalendarEvent AddMeetingFromOutlook(string mailbox, DateTimeOffset start, DateTimeOffset end, string subject)
    {
        var e = new CalendarEvent($"AAMk{Guid.NewGuid():N}", mailbox, start, end, subject, BookingKey: null, JoinUrl: null);
        Mailbox(mailbox)[e.Id] = e;
        return e;
    }

    /// <summary>Supprimer un événement depuis Outlook (une rencontre perso, ou l'entrevue elle-même).</summary>
    public bool DeleteFromOutlook(string mailbox, string eventId) => Mailbox(mailbox).TryRemove(eventId, out _);

    public IReadOnlyList<CalendarEvent> Events(string mailbox) => Mailbox(mailbox).Values.ToList();

    public int CountEvents(Func<CalendarEvent, bool> predicate) => _mailboxes.Values.Sum(m => m.Values.Count(predicate));

    private ConcurrentDictionary<string, CalendarEvent> Mailbox(string mailbox) =>
        _mailboxes.GetOrAdd(mailbox, _ => new ConcurrentDictionary<string, CalendarEvent>());

    private void Throttle(string mailbox)
    {
        var window = _writes.GetOrAdd(mailbox, _ => new Queue<DateTimeOffset>());
        lock (window)
        {
            var now = DateTimeOffset.UtcNow;
            while (window.Count > 0 && now - window.Peek() > _o.Window) window.Dequeue();
            if (window.Count >= _o.MaxWritesPerMailboxPerWindow)
            {
                Interlocked.Increment(ref _throttled);
                throw new RetryLaterException(_o.RetryAfter, $"Graph 429 (ApplicationThrottled) pour {mailbox}");
            }
            window.Enqueue(now);
        }
    }

    private Task Latency(CancellationToken ct) =>
        _o.MaxLatency <= TimeSpan.Zero ? Task.CompletedTask
            : Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next((int)_o.MinLatency.TotalMilliseconds, (int)_o.MaxLatency.TotalMilliseconds)), ct);
}

public sealed class FakeGraphOptions
{
    public TimeSpan MinLatency { get; set; } = TimeSpan.FromMilliseconds(40);
    public TimeSpan MaxLatency { get; set; } = TimeSpan.FromMilliseconds(150);
    public int MaxWritesPerMailboxPerWindow { get; set; } = 4;
    public TimeSpan Window { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(1);
    /// <summary>Proportion des créations qui réussissent chez Exchange mais dont la réponse se perd.</summary>
    public double AmbiguousFailureRate { get; set; }
}

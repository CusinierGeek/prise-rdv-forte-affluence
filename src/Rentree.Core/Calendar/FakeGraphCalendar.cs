using System.Collections.Concurrent;
using Rentree.Core.Messaging;

namespace Rentree.Core.Calendar;

/// <summary>
/// Exchange Online / Microsoft Graph simulator, faithful to what breaks for real:
/// latency, per-mailbox 429 throttling, and <b>ambiguous failure</b> (the event is created and
/// the Teams invitation goes out, but the HTTP response is lost: the caller does not know whether it worked).
/// It counts "sent" invitations and cancellations to prove there are no duplicates.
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
    /// Invitations sent while another one for the same booking was still valid (not cancelled).
    /// Must always be 0. A reassignment (cancellation then new invitation) is not one.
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
            throw new TimeoutException("Graph: request timed out (the event was created anyway).");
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

    // --- What the interviewer does directly in Outlook (outside the platform) ---

    public CalendarEvent AddMeetingFromOutlook(string mailbox, DateTimeOffset start, DateTimeOffset end, string subject)
    {
        var e = new CalendarEvent($"AAMk{Guid.NewGuid():N}", mailbox, start, end, subject, BookingKey: null, JoinUrl: null);
        Mailbox(mailbox)[e.Id] = e;
        return e;
    }

    /// <summary>Drag an event to another time in Outlook (a personal meeting, or the interview itself).</summary>
    public bool MoveInOutlook(string mailbox, string eventId, DateTimeOffset start, DateTimeOffset end)
    {
        var events = Mailbox(mailbox);
        if (!events.TryGetValue(eventId, out var e)) return false;
        events[eventId] = e with { Start = start, End = end };
        return true;
    }

    /// <summary>Delete an event from Outlook (a personal meeting, or the interview itself).</summary>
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
                throw new RetryLaterException(_o.RetryAfter, $"Graph 429 (ApplicationThrottled) for {mailbox}");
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
    /// <summary>Share of creations that succeed at Exchange but whose response is lost.</summary>
    public double AmbiguousFailureRate { get; set; }
}

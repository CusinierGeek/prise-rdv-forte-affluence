namespace Rentree.Core.Domain;

/// <summary>
/// The Exchange calendar ALWAYS has the last word: if the interviewer is busy in Outlook, the interview does not hold.
/// The only thing an organization configures is how to recover.
/// </summary>
public enum ConflictResolution
{
    /// <summary>Same time, another free interviewer (the candidate receives a new invitation); otherwise ask them to choose.</summary>
    ReassignThenAsk = 0,
    /// <summary>Always ask the candidate to pick a new time (e.g. interview with a specific person).</summary>
    AskCandidate = 1,
}

/// <summary>
/// <see cref="Blocked"/>: an Outlook meeting overlaps the slot; it reopens when the meeting goes away.
/// <see cref="Withdrawn"/>: the interviewer removed one of our interviews from Outlook, i.e. said they will not be
/// there. No Outlook meeting backs that decision, so reconciliation must never reopen it.
/// </summary>
public enum SlotStatus { Open = 0, Blocked = 1, Withdrawn = 2 }

public enum BookingStatus { Confirmed = 0, NeedsReschedule = 1, Cancelled = 2 }

public enum CalendarSyncStatus { Pending = 0, Synced = 1, Removed = 2 }

/// <summary>A tenant (a client organization). Its configuration lives in data, not in code.</summary>
public sealed class Tenant
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Slug { get; set; }
    public required string Name { get; set; }
    public string PrimaryColor { get; set; } = "#1f4fd1";
    public string Locale { get; set; } = "fr-CA";
    public ConflictResolution ConflictResolution { get; set; } = ConflictResolution.ReassignThenAsk;
    /// <summary>Requests-per-second budget for this tenant: a noisy tenant does not slow down the others.</summary>
    public int RequestsPerSecond { get; set; } = 300;
}

public sealed class Interviewer
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid TenantId { get; set; }
    public required string Name { get; set; }
    /// <summary>Exchange Online mailbox (UPN) used with Microsoft Graph.</summary>
    public required string Mailbox { get; set; }
}

public sealed class Campaign
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid TenantId { get; set; }
    public required string Name { get; set; }
    public string TimeZone { get; set; } = "America/Toronto";
    public int DurationMinutes { get; set; } = 30;
}

/// <summary>An interview slot. <see cref="BookedCount"/> is the counter guarded by a conditional update.</summary>
public sealed class Slot
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid TenantId { get; set; }
    public Guid CampaignId { get; set; }
    public Guid InterviewerId { get; set; }
    public Interviewer? Interviewer { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public int Capacity { get; set; } = 1;
    public int BookedCount { get; set; }
    public SlotStatus Status { get; set; } = SlotStatus.Open;
}

public sealed class Booking
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid TenantId { get; set; }
    public Guid CampaignId { get; set; }
    public Guid SlotId { get; set; }
    public Slot? Slot { get; set; }
    public required string CandidateId { get; set; }
    public required string CandidateEmail { get; set; }
    public BookingStatus Status { get; set; } = BookingStatus.Confirmed;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? CalendarEventId { get; set; }
    public CalendarSyncStatus CalendarSync { get; set; } = CalendarSyncStatus.Pending;
}

/// <summary>Local mirror of a meeting an interviewer added themselves in Outlook.</summary>
public sealed class ExternalBusy
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid TenantId { get; set; }
    public Guid InterviewerId { get; set; }
    public required string ExternalEventId { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
}

/// <summary>Microsoft Graph subscription (change notifications) on an interviewer's calendar.</summary>
public sealed class CalendarSubscription
{
    public required string Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid InterviewerId { get; set; }
    public required string ClientState { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>Transactional outbox pattern: the message is written in the same transaction as the booking.</summary>
public sealed class OutboxMessage
{
    public long Id { get; set; }
    public Guid MessageId { get; set; } = Guid.CreateVersion7();
    public Guid TenantId { get; set; }
    public required string Type { get; set; }
    public required string SessionKey { get; set; }
    public required string Payload { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DispatchedAt { get; set; }
}

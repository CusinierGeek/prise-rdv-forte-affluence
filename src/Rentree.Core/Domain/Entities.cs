namespace Rentree.Core.Domain;

/// <summary>
/// L'agenda Exchange a TOUJOURS le dernier mot : si l'intervieweur est occupé dans Outlook, l'entrevue ne tient pas.
/// La seule chose qu'une organisation configure, c'est la façon de retomber sur ses pieds.
/// </summary>
public enum ConflictResolution
{
    /// <summary>Même heure, autre intervieweur libre (le candidat reçoit une nouvelle invitation) ; sinon on lui demande de choisir.</summary>
    ReassignThenAsk = 0,
    /// <summary>Toujours demander au candidat de choisir une nouvelle heure (ex. : entrevue avec une personne précise).</summary>
    AskCandidate = 1,
}

public enum SlotStatus { Open = 0, Blocked = 1 }

public enum BookingStatus { Confirmed = 0, NeedsReschedule = 1, Cancelled = 2 }

public enum CalendarSyncStatus { Pending = 0, Synced = 1, Removed = 2 }

/// <summary>Un locataire (une organisation cliente). Sa configuration vit en données, pas en code.</summary>
public sealed class Tenant
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Slug { get; set; }
    public required string Name { get; set; }
    public string PrimaryColor { get; set; } = "#1f4fd1";
    public string Locale { get; set; } = "fr-CA";
    public ConflictResolution ConflictResolution { get; set; } = ConflictResolution.ReassignThenAsk;
    /// <summary>Budget de requêtes par seconde pour ce locataire : un locataire bruyant ne ralentit pas les autres.</summary>
    public int RequestsPerSecond { get; set; } = 300;
}

public sealed class Interviewer
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid TenantId { get; set; }
    public required string Name { get; set; }
    /// <summary>Boîte Exchange Online (UPN) utilisée avec Microsoft Graph.</summary>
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

/// <summary>Une plage d'entrevue. <see cref="BookedCount"/> est le compteur protégé par une mise à jour conditionnelle.</summary>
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

/// <summary>Miroir local d'une rencontre qu'un intervieweur a ajoutée lui-même dans Outlook.</summary>
public sealed class ExternalBusy
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid TenantId { get; set; }
    public Guid InterviewerId { get; set; }
    public required string ExternalEventId { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
}

/// <summary>Abonnement Microsoft Graph (notifications de changement) sur le calendrier d'un intervieweur.</summary>
public sealed class CalendarSubscription
{
    public required string Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid InterviewerId { get; set; }
    public required string ClientState { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>Patron « transactional outbox » : le message est écrit dans la même transaction que la réservation.</summary>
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

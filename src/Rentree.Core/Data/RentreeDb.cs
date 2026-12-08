using Microsoft.EntityFrameworkCore;
using Rentree.Core.Domain;
using Rentree.Core.Tenancy;

namespace Rentree.Core.Data;

public sealed class RentreeDb(DbContextOptions<RentreeDb> options, ITenantContext tenant) : DbContext(options)
{
    // Propriété du contexte : EF Core la paramètre à chaque requête (le modèle mis en cache reste valide).
    private Guid? CurrentTenantId => tenant.TenantId;

    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<Interviewer> Interviewers => Set<Interviewer>();
    public DbSet<Campaign> Campaigns => Set<Campaign>();
    public DbSet<Slot> Slots => Set<Slot>();
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<ExternalBusy> ExternalBusy => Set<ExternalBusy>();
    public DbSet<CalendarSubscription> CalendarSubscriptions => Set<CalendarSubscription>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Tenant>(e =>
        {
            e.HasIndex(x => x.Slug).IsUnique();
            e.Property(x => x.Slug).HasMaxLength(64);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.PrimaryColor).HasMaxLength(16);
            e.Property(x => x.Locale).HasMaxLength(10);
        });

        b.Entity<Interviewer>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.HasIndex(x => new { x.TenantId, x.Mailbox }).IsUnique();
            e.Property(x => x.Mailbox).HasMaxLength(320);
        });

        b.Entity<Campaign>(e => e.HasQueryFilter(x => x.TenantId == CurrentTenantId));

        b.Entity<Slot>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            // Liste des plages disponibles d'une campagne, triées par heure.
            e.HasIndex(x => new { x.TenantId, x.CampaignId, x.Status, x.StartsAt });
            // Recherche des plages d'un intervieweur qui chevauchent une rencontre Outlook.
            e.HasIndex(x => new { x.TenantId, x.InterviewerId, x.StartsAt });
            // Dernière ligne de défense : même un bogue applicatif ne peut pas surréserver.
            e.ToTable(t => t.HasCheckConstraint("CK_Slot_Capacity",
                "\"BookedCount\" >= 0 AND \"BookedCount\" <= \"Capacity\""));
        });

        b.Entity<Booking>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.Property(x => x.CandidateId).HasMaxLength(100);
            e.Property(x => x.CandidateEmail).HasMaxLength(320);
            // Un candidat = une seule réservation confirmée par campagne. Rend le double-clic inoffensif.
            e.HasIndex(x => new { x.TenantId, x.CampaignId, x.CandidateId })
                .IsUnique()
                .HasFilter("\"Status\" = 0")
                .HasDatabaseName("UX_Booking_OneConfirmedPerCandidate");
            e.HasIndex(x => new { x.TenantId, x.SlotId });
        });

        b.Entity<ExternalBusy>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.HasIndex(x => new { x.TenantId, x.InterviewerId, x.ExternalEventId }).IsUnique();
        });

        // Pas de filtre : la résolution se fait avant de connaître le locataire (webhook entrant).
        b.Entity<CalendarSubscription>(e => e.Property(x => x.ClientState).HasMaxLength(128));

        // Pas de filtre : le répartiteur d'outbox traite tous les locataires.
        b.Entity<OutboxMessage>(e =>
        {
            e.Property(x => x.Type).HasMaxLength(100);
            e.Property(x => x.SessionKey).HasMaxLength(200);
            e.Property(x => x.Payload).HasColumnType("jsonb");
            e.HasIndex(x => x.Id).HasFilter("\"DispatchedAt\" IS NULL").HasDatabaseName("IX_Outbox_Pending");
        });
    }
}

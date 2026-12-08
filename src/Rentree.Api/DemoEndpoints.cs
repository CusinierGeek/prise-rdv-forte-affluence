using Microsoft.EntityFrameworkCore;
using Rentree.Core.Calendar;
using Rentree.Core.Data;
using Rentree.Core.Domain;
using Rentree.Core.Messaging;
using Rentree.Core.Security;
using Rentree.Core.Tenancy;

namespace Rentree.Api;

public sealed record LinksRequest(string Tenant, int Count = 1);
public sealed record LinkDto(string CandidateId, string Email, string Token);
public sealed record OutlookMeetingRequest(string Tenant, string Mailbox, DateTimeOffset StartsAt, int Minutes = 60, string Subject = "Rencontre d'équipe");

/// <summary>
/// Demo tools (disabled outside demo mode): generate the links candidates would receive,
/// simulate an interviewer adding a meeting in Outlook, and check the invariants.
/// </summary>
public static class DemoEndpoints
{
    public static void MapDemoEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/dev");

        g.MapPost("/links", async (LinksRequest req, RentreeDb db, ITenantContext tenant, LinkSigner signer, CancellationToken ct) =>
        {
            var t = await db.Tenants.FirstOrDefaultAsync(x => x.Slug == req.Tenant, ct);
            if (t is null) return Results.NotFound();
            tenant.Set(t.Id);
            var campaign = await db.Campaigns.FirstAsync(ct);
            var batch = Guid.NewGuid().ToString("N")[..6];
            var links = Enumerable.Range(1, Math.Clamp(req.Count, 1, 50_000)).Select(i =>
            {
                var id = $"cand-{batch}-{i:0000}";
                var email = $"{id}@candidates.example";
                return new LinkDto(id, email, signer.Create(new CandidateLink(t.Id, campaign.Id, id, email, DateTimeOffset.UtcNow.AddDays(14))));
            });
            return Results.Ok(links);
        });

        g.MapGet("/tenants", async (RentreeDb db, CancellationToken ct) =>
        {
            var tenants = await db.Tenants.AsNoTracking().ToListAsync(ct);
            var interviewers = await db.Interviewers.IgnoreQueryFilters().AsNoTracking().OrderBy(i => i.Mailbox).ToListAsync(ct);
            return tenants.Select(t => new
            {
                t.Slug, t.Name, t.PrimaryColor, ConflictResolution = t.ConflictResolution.ToString(),
                Mailboxes = interviewers.Where(i => i.TenantId == t.Id).Select(i => i.Mailbox),
            });
        });

        // Simulates: the interviewer adds a meeting in Outlook, then Graph calls our webhook.
        g.MapPost("/outlook/meetings", async (OutlookMeetingRequest req, RentreeDb db, FakeGraphCalendar graph, GraphWebhookIngest ingest, CancellationToken ct) =>
        {
            var t = await db.Tenants.FirstOrDefaultAsync(x => x.Slug == req.Tenant, ct);
            if (t is null) return Results.NotFound();
            var iv = await db.Interviewers.IgnoreQueryFilters().FirstOrDefaultAsync(i => i.TenantId == t.Id && i.Mailbox == req.Mailbox, ct);
            if (iv is null) return Results.NotFound();
            var sub = await db.CalendarSubscriptions.FirstAsync(s => s.InterviewerId == iv.Id, ct);

            var ev = graph.AddMeetingFromOutlook(iv.Mailbox, req.StartsAt, req.StartsAt.AddMinutes(req.Minutes), req.Subject);
            await ingest.IngestAsync([new GraphNotification(sub.Id, sub.ClientState, "created", $"Users/{iv.Mailbox}/Events/{ev.Id}", new GraphResourceData(ev.Id))], ct);
            return Results.Ok(new { eventId = ev.Id, ev.Start, ev.End });
        });

        g.MapDelete("/outlook/meetings/{tenant}/{mailbox}/{eventId}", async (string tenant, string mailbox, string eventId,
            RentreeDb db, FakeGraphCalendar graph, GraphWebhookIngest ingest, CancellationToken ct) =>
        {
            var sub = await db.CalendarSubscriptions.Join(db.Interviewers.IgnoreQueryFilters(), s => s.InterviewerId, i => i.Id, (s, i) => new { s, i })
                .Join(db.Tenants, x => x.i.TenantId, t => t.Id, (x, t) => new { x.s, x.i, t })
                .Where(x => x.i.Mailbox == mailbox && x.t.Slug == tenant).Select(x => x.s).FirstOrDefaultAsync(ct);
            if (sub is null || !graph.DeleteFromOutlook(mailbox, eventId)) return Results.NotFound();
            await ingest.IngestAsync([new GraphNotification(sub.Id, sub.ClientState, "deleted", $"Users/{mailbox}/Events/{eventId}", new GraphResourceData(eventId))], ct);
            return Results.NoContent();
        });

        // What an interviewer's Exchange calendar contains (platform interviews and personal meetings).
        g.MapGet("/outlook/{mailbox}", (string mailbox, FakeGraphCalendar graph) =>
            graph.Events(mailbox).OrderBy(e => e.Start).Select(e => new { e.Id, e.Start, e.End, e.Subject, own = e.BookingKey is not null, e.JoinUrl }));

        g.MapPost("/reconcile", async (ReconciliationScheduler scheduler, CancellationToken ct) =>
            Results.Ok(new { scheduled = await scheduler.ScheduleAllAsync(ct) }));

        g.MapGet("/stats", async (RentreeDb db, FakeGraphCalendar graph, FakeNotifier notifier, IServiceProvider sp, CancellationToken ct) =>
        {
            var tenants = await db.Tenants.AsNoTracking().ToListAsync(ct);
            var perTenant = new List<object>();
            foreach (var t in tenants)
            {
                var slots = db.Slots.IgnoreQueryFilters().Where(s => s.TenantId == t.Id);
                var bookings = db.Bookings.IgnoreQueryFilters().Where(b => b.TenantId == t.Id);
                perTenant.Add(new
                {
                    t.Slug,
                    slots = await slots.CountAsync(ct),
                    slotsFull = await slots.CountAsync(s => s.BookedCount >= s.Capacity, ct),
                    slotsBlocked = await slots.CountAsync(s => s.Status != SlotStatus.Open, ct),
                    confirmed = await bookings.CountAsync(b => b.Status == BookingStatus.Confirmed, ct),
                    needsReschedule = await bookings.CountAsync(b => b.Status == BookingStatus.NeedsReschedule, ct),
                    calendarSynced = await bookings.CountAsync(b => b.Status == BookingStatus.Confirmed && b.CalendarSync == CalendarSyncStatus.Synced, ct),
                });
            }

            return Results.Ok(new
            {
                tenants = perTenant,
                invariants = new
                {
                    // Each slot's counter = actual number of confirmed bookings.
                    slotCounterMismatches = await Scalar(db, """
                        SELECT count(*)::int AS "Value" FROM "Slots" s
                        WHERE s."BookedCount" <> (SELECT count(*) FROM "Bookings" b WHERE b."SlotId" = s."Id" AND b."Status" = 0)
                        """, ct),
                    overbookedSlots = await Scalar(db, """SELECT count(*)::int AS "Value" FROM "Slots" WHERE "BookedCount" > "Capacity" """, ct),
                    candidatesWithMultipleBookings = await Scalar(db, """
                        SELECT count(*)::int AS "Value" FROM (SELECT 1 FROM "Bookings" WHERE "Status" = 0
                        GROUP BY "TenantId", "CampaignId", "CandidateId" HAVING count(*) > 1) x
                        """, ct),
                },
                integration = new
                {
                    outboxPending = await db.Outbox.CountAsync(m => m.DispatchedAt == null, ct),
                    busInFlight = sp.GetService<InMemoryBus>()?.InFlight,
                    deadLetters = sp.GetService<InMemoryBus>()?.DeadLetters.Count,
                    teamsInvitationsSent = graph.InvitationsSent,
                    duplicateInvitations = graph.DuplicateInvitations,
                    cancellationsSent = graph.CancellationsSent,
                    graphAmbiguousFailures = graph.AmbiguousFailures,
                    graphThrottled429 = graph.ThrottledCount,
                    emailsSent = notifier.Sent.Count,
                },
            });
        });
    }

    private static Task<int> Scalar(RentreeDb db, string sql, CancellationToken ct) =>
#pragma warning disable EF1002 // constant SQL, no user input
        db.Database.SqlQueryRaw<int>(sql).SingleAsync(ct);
#pragma warning restore EF1002
}

using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Rentree.Core.Domain;

namespace Rentree.Core.Data;

/// <summary>
/// Données de démonstration : deux organisations qui résolvent différemment les conflits avec Outlook,
/// 12 intervieweurs chacune, une semaine d'entrevues de 30 minutes (720 plages par organisation).
/// Avec 1 000 candidats pour 720 plages, la démo montre aussi le cas « complet ».
/// </summary>
public static class DevSeeder
{
    public static readonly (string Slug, string Name, string Color, ConflictResolution Resolution)[] Tenants =
    [
        ("college-horizon", "Collège Horizon", "#0b6e4f", ConflictResolution.ReassignThenAsk),
        ("sante-boreal", "Groupe Santé Boréal", "#6d28d9", ConflictResolution.AskCandidate),
    ];

    public static async Task SeedAsync(RentreeDb db, int interviewersPerTenant = 12, CancellationToken ct = default)
    {
        if (await db.Tenants.AnyAsync(ct)) return;

        var tz = TimeZoneInfo.FindSystemTimeZoneById("America/Toronto");
        var firstDay = NextMonday(DateOnly.FromDateTime(DateTime.UtcNow));

        foreach (var (slug, name, color, resolution) in Tenants)
        {
            var tenant = new Tenant { Slug = slug, Name = name, PrimaryColor = color, ConflictResolution = resolution };
            var campaign = new Campaign { TenantId = tenant.Id, Name = "Entrevues de la rentrée" };
            db.Add(tenant);
            db.Add(campaign);

            for (var i = 1; i <= interviewersPerTenant; i++)
            {
                var iv = new Interviewer { TenantId = tenant.Id, Name = $"Intervieweur·e {i:00}", Mailbox = $"iv{i:00}@{slug}.example" };
                db.Add(iv);
                db.Add(new CalendarSubscription
                {
                    Id = $"sub-{slug}-{i:00}",
                    TenantId = tenant.Id,
                    InterviewerId = iv.Id,
                    ClientState = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(3),
                });

                for (var d = 0; d < 5; d++)
                foreach (var hour in new[] { 9, 10, 11, 13, 14, 15 })
                foreach (var minute in new[] { 0, 30 })
                {
                    var local = firstDay.AddDays(d).ToDateTime(new TimeOnly(hour, minute));
                    var start = new DateTimeOffset(local, tz.GetUtcOffset(local)).ToUniversalTime();
                    db.Add(new Slot
                    {
                        TenantId = tenant.Id, CampaignId = campaign.Id, InterviewerId = iv.Id,
                        StartsAt = start, EndsAt = start.AddMinutes(campaign.DurationMinutes),
                    });
                }
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private static DateOnly NextMonday(DateOnly from)
    {
        var days = ((int)DayOfWeek.Monday - (int)from.DayOfWeek + 7) % 7;
        return from.AddDays(days == 0 ? 7 : days);
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Rentree.Core.Data;
using Rentree.Core.Domain;
using Rentree.Core.Tenancy;

namespace Rentree.Core.Bookings;

/// <summary>
/// Ce que voit le candidat : une heure et le nombre de places restantes, toutes plages d'intervieweurs confondues.
/// Pour lui, 9 h 00 avec l'intervieweur A ou B, c'est la même chose ; c'est ce qui casse l'effet de foule.
/// </summary>
public sealed record TimeOption(DateTimeOffset StartsAt, DateTimeOffset EndsAt, int Remaining);

/// <summary>
/// Lecture des heures disponibles. À 9 h, mille personnes chargent la même liste : un micro-cache de 2 secondes
/// (HybridCache, qui protège aussi contre la ruée sur une clé expirée) transforme mille requêtes SQL en une.
/// Une liste légèrement périmée est acceptable : la réservation, elle, est toujours vérifiée en base.
/// </summary>
public sealed class AvailabilityQuery(RentreeDb db, ITenantContext tenant, HybridCache cache)
{
    private static readonly HybridCacheEntryOptions MicroCache = new()
    {
        Expiration = TimeSpan.FromSeconds(2),
        LocalCacheExpiration = TimeSpan.FromSeconds(2),
    };

    public ValueTask<List<TimeOption>> OpenTimesAsync(Guid campaignId, CancellationToken ct) =>
        cache.GetOrCreateAsync(Key(campaignId), (db, campaignId),
            static (state, token) => new ValueTask<List<TimeOption>>(
                ByTime(Open(state.db, state.campaignId)).OrderBy(g => g.Key.StartsAt).Select(ToOption).ToListAsync(token)),
            MicroCache, cancellationToken: ct);

    public ValueTask InvalidateAsync(Guid campaignId, CancellationToken ct) => cache.RemoveAsync(Key(campaignId), ct);

    /// <summary>Heures encore libres les plus proches de celle qui vient d'être remplie (requête fraîche, sans cache).</summary>
    public async Task<List<TimeOption>> AlternativesAsync(Guid campaignId, DateTimeOffset near, int count, CancellationToken ct)
    {
        var open = Open(db, campaignId);
        var after = await ByTime(open.Where(s => s.StartsAt > near))
            .OrderBy(g => g.Key.StartsAt).Take(count).Select(ToOption).ToListAsync(ct);
        if (after.Count >= count) return after;
        var before = await ByTime(open.Where(s => s.StartsAt < near))
            .OrderByDescending(g => g.Key.StartsAt).Take(count - after.Count).Select(ToOption).ToListAsync(ct);
        return before.Concat(after).OrderBy(t => t.StartsAt).ToList();
    }

    private string Key(Guid campaignId) => $"times:{tenant.TenantId:N}:{campaignId:N}";

    private static IQueryable<Slot> Open(RentreeDb db, Guid campaignId) =>
        db.Slots.AsNoTracking()
            .Where(s => s.CampaignId == campaignId && s.Status == SlotStatus.Open && s.BookedCount < s.Capacity);

    private static IQueryable<IGrouping<TimeKey, Slot>> ByTime(IQueryable<Slot> q) =>
        q.GroupBy(s => new TimeKey { StartsAt = s.StartsAt, EndsAt = s.EndsAt });

    private static readonly System.Linq.Expressions.Expression<Func<IGrouping<TimeKey, Slot>, TimeOption>> ToOption =
        g => new TimeOption(g.Key.StartsAt, g.Key.EndsAt, g.Sum(s => s.Capacity - s.BookedCount));

    private sealed class TimeKey
    {
        public DateTimeOffset StartsAt { get; init; }
        public DateTimeOffset EndsAt { get; init; }
    }
}

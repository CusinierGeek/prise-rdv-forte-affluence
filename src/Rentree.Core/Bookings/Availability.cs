using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Rentree.Core.Data;
using Rentree.Core.Domain;
using Rentree.Core.Tenancy;

namespace Rentree.Core.Bookings;

/// <summary>
/// What the candidate sees: a time and the number of remaining spots, across all interviewers' slots.
/// To them, 9:00 with interviewer A or B is the same thing; that is what breaks the thundering herd.
/// </summary>
public sealed record TimeOption(DateTimeOffset StartsAt, DateTimeOffset EndsAt, int Remaining);

/// <summary>
/// Reads available times. At 9 a.m. a thousand people load the same list: a 2-second micro-cache
/// (HybridCache, which also protects against stampedes on an expired key) turns a thousand SQL queries into one.
/// A slightly stale list is acceptable: the booking itself is always checked against the database.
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

    /// <summary>Free times closest to the one that just filled up (fresh query, no cache).</summary>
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

    /// <summary>Bookable slots: open, with room, and not already started.</summary>
    private static IQueryable<Slot> Open(RentreeDb db, Guid campaignId)
    {
        var now = DateTimeOffset.UtcNow;
        return db.Slots.AsNoTracking()
            .Where(s => s.CampaignId == campaignId && s.Status == SlotStatus.Open && s.BookedCount < s.Capacity && s.StartsAt > now);
    }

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

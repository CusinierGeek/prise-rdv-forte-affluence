using Microsoft.EntityFrameworkCore;
using Npgsql;
using Rentree.Core.Data;

namespace Rentree.Core.Bookings;

public sealed record ClaimedSlot(Guid SlotId, Guid InterviewerId, DateTimeOffset StartsAt, DateTimeOffset EndsAt);

/// <summary>
/// Pick AND book a slot in a single statement. Used by candidate booking and by
/// automatic reassignment when Exchange invalidates an interview.
/// </summary>
public static class SlotClaims
{
    private const int MaxAttempts = 6;

    /// <summary>
    /// Always SKIP LOCKED: the transaction NEVER waits for a lock, so it cannot take part in any
    /// deadlock (by construction). Since a skipped row is not necessarily taken (rollback in progress,
    /// capacity &gt; 1), we retry after a short random pause while the committed state still shows room.
    /// </summary>
    /// <remarks>
    /// Previous version: a 2nd attempt with blocking FOR UPDATE. Under 10,000 simultaneous clicks, PostgreSQL
    /// detected deadlocks there (a transaction waiting on a row that fails the recheck moves on to the next one
    /// while keeping its locks; three transactions ended up waiting on each other in a cycle).
    /// </remarks>
    public static async Task<ClaimedSlot?> ClaimAsync(RentreeDb db, Guid tenantId, Guid campaignId, DateTimeOffset at,
        bool firstAvailable, Guid? excludeInterviewer, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var claimed = await ClaimOnceAsync(db, tenantId, campaignId, at, firstAvailable, excludeInterviewer, ct);
            if (claimed is not null) return claimed;
            if (!await AnyOpenAsync(db, tenantId, campaignId, at, firstAvailable, excludeInterviewer, ct)) return null;
            // Skipped locks belong to transactions that last a few milliseconds.
            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(2, 10) * (attempt + 1)), ct);
        }
        return null;
    }

    private static async Task<ClaimedSlot?> ClaimOnceAsync(RentreeDb db, Guid tenantId, Guid campaignId, DateTimeOffset at,
        bool firstAvailable, Guid? excludeInterviewer, CancellationToken ct)
    {
        // Raw SQL: EF global query filters do not apply, hence the explicit "TenantId".
        // Variable fragments are constants; values are parameterized.
        var timeFilter = firstAvailable ? "\"StartsAt\" >= @at" : "\"StartsAt\" = @at";
        var order = firstAvailable ? "\"StartsAt\", \"BookedCount\", \"Id\"" : "\"BookedCount\", \"Id\"";
        // FOR NO KEY UPDATE: no key column changes, so the strongest lock is not needed.
        var sql = $"""
            UPDATE "Slots" SET "BookedCount" = "BookedCount" + 1
            WHERE "Id" = (
                SELECT "Id" FROM "Slots"
                WHERE "TenantId" = @tenant AND "CampaignId" = @campaign AND {timeFilter}
                  AND "Status" = 0 AND "BookedCount" < "Capacity" AND "StartsAt" > now()
                  AND (@exclude::uuid IS NULL OR "InterviewerId" <> @exclude::uuid)
                ORDER BY {order}
                LIMIT 1
                FOR NO KEY UPDATE SKIP LOCKED)
            RETURNING "Id" AS "SlotId", "InterviewerId", "StartsAt", "EndsAt"
            """;
#pragma warning disable EF1002 // constant fragments, parameterized values
        var rows = await db.Database.SqlQueryRaw<ClaimedSlot>(sql,
                new NpgsqlParameter("tenant", tenantId),
                new NpgsqlParameter("campaign", campaignId),
                new NpgsqlParameter("at", at.ToUniversalTime()),
                new NpgsqlParameter("exclude", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)excludeInterviewer ?? DBNull.Value })
            .ToListAsync(ct);
#pragma warning restore EF1002
        return rows.SingleOrDefault();
    }

    /// <summary>According to the committed state (READ COMMITTED), is there at least one spot matching the request?</summary>
    private static Task<bool> AnyOpenAsync(RentreeDb db, Guid tenantId, Guid campaignId, DateTimeOffset at,
        bool firstAvailable, Guid? excludeInterviewer, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        return db.Slots.IgnoreQueryFilters().AnyAsync(s => s.TenantId == tenantId && s.CampaignId == campaignId
            && (firstAvailable ? s.StartsAt >= at : s.StartsAt == at) && s.StartsAt > now
            && (excludeInterviewer == null || s.InterviewerId != excludeInterviewer)
            && s.Status == Domain.SlotStatus.Open && s.BookedCount < s.Capacity, ct);
    }
}

using Microsoft.EntityFrameworkCore;
using Npgsql;
using Rentree.Core.Data;

namespace Rentree.Core.Bookings;

public sealed record ClaimedSlot(Guid SlotId, Guid InterviewerId, DateTimeOffset StartsAt, DateTimeOffset EndsAt);

/// <summary>
/// Choisir ET réserver une plage en une seule instruction. Utilisé par la réservation du candidat et par
/// la réattribution automatique quand Exchange invalide une entrevue.
/// </summary>
public static class SlotClaims
{
    private const int MaxAttempts = 6;

    /// <summary>
    /// Toujours SKIP LOCKED : la transaction n'attend JAMAIS un verrou, donc elle ne peut participer à aucun
    /// interblocage (par construction). Une ligne sautée n'étant pas forcément prise (rollback en cours,
    /// capacité &gt; 1), on réessaie après une courte pause aléatoire tant que l'état validé montre de la place.
    /// </summary>
    /// <remarks>
    /// Version précédente : un 2e essai en FOR UPDATE bloquant. Sous 10 000 clics simultanés, PostgreSQL y
    /// détectait des interblocages (une transaction qui attend une ligne refusée au re-contrôle passe à la
    /// suivante en conservant ses verrous ; trois transactions finissaient par s'attendre en cycle).
    /// </remarks>
    public static async Task<ClaimedSlot?> ClaimAsync(RentreeDb db, Guid tenantId, Guid campaignId, DateTimeOffset at,
        bool firstAvailable, Guid? excludeInterviewer, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var claimed = await ClaimOnceAsync(db, tenantId, campaignId, at, firstAvailable, excludeInterviewer, ct);
            if (claimed is not null) return claimed;
            if (!await AnyOpenAsync(db, tenantId, campaignId, at, firstAvailable, excludeInterviewer, ct)) return null;
            // Les verrous sautés appartiennent à des transactions de quelques millisecondes.
            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(2, 10) * (attempt + 1)), ct);
        }
        return null;
    }

    private static async Task<ClaimedSlot?> ClaimOnceAsync(RentreeDb db, Guid tenantId, Guid campaignId, DateTimeOffset at,
        bool firstAvailable, Guid? excludeInterviewer, CancellationToken ct)
    {
        // SQL brut : les filtres globaux d'EF ne s'appliquent pas, d'où le "TenantId" explicite.
        // Les fragments variables sont des constantes ; les valeurs sont paramétrées.
        var timeFilter = firstAvailable ? "\"StartsAt\" >= @at" : "\"StartsAt\" = @at";
        var order = firstAvailable ? "\"StartsAt\", \"BookedCount\", \"Id\"" : "\"BookedCount\", \"Id\"";
        // FOR NO KEY UPDATE : on ne modifie aucune clé ; pas besoin du verrou le plus fort.
        var sql = $"""
            UPDATE "Slots" SET "BookedCount" = "BookedCount" + 1
            WHERE "Id" = (
                SELECT "Id" FROM "Slots"
                WHERE "TenantId" = @tenant AND "CampaignId" = @campaign AND {timeFilter}
                  AND "Status" = 0 AND "BookedCount" < "Capacity"
                  AND (@exclude::uuid IS NULL OR "InterviewerId" <> @exclude::uuid)
                ORDER BY {order}
                LIMIT 1
                FOR NO KEY UPDATE SKIP LOCKED)
            RETURNING "Id" AS "SlotId", "InterviewerId", "StartsAt", "EndsAt"
            """;
#pragma warning disable EF1002 // fragments constants, valeurs paramétrées
        var rows = await db.Database.SqlQueryRaw<ClaimedSlot>(sql,
                new NpgsqlParameter("tenant", tenantId),
                new NpgsqlParameter("campaign", campaignId),
                new NpgsqlParameter("at", at.ToUniversalTime()),
                new NpgsqlParameter("exclude", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)excludeInterviewer ?? DBNull.Value })
            .ToListAsync(ct);
#pragma warning restore EF1002
        return rows.SingleOrDefault();
    }

    /// <summary>Selon l'état validé (READ COMMITTED), reste-t-il au moins une place correspondant à la demande ?</summary>
    private static Task<bool> AnyOpenAsync(RentreeDb db, Guid tenantId, Guid campaignId, DateTimeOffset at,
        bool firstAvailable, Guid? excludeInterviewer, CancellationToken ct) =>
        db.Slots.IgnoreQueryFilters().AnyAsync(s => s.TenantId == tenantId && s.CampaignId == campaignId
            && (firstAvailable ? s.StartsAt >= at : s.StartsAt == at)
            && (excludeInterviewer == null || s.InterviewerId != excludeInterviewer)
            && s.Status == Domain.SlotStatus.Open && s.BookedCount < s.Capacity, ct);
}

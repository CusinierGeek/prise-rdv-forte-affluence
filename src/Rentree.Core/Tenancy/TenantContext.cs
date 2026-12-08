namespace Rentree.Core.Tenancy;

/// <summary>
/// Locataire de la requête ou du message en cours. Il est fixé une seule fois, à partir du lien signé
/// (candidat), de l'abonnement Graph (webhook) ou de l'enveloppe du message (worker).
/// Tant qu'il n'est pas fixé, les filtres globaux d'EF Core ne retournent aucune ligne : on échoue fermé.
/// </summary>
public interface ITenantContext
{
    Guid? TenantId { get; }
    void Set(Guid tenantId);
}

public sealed class TenantContext : ITenantContext
{
    public Guid? TenantId { get; private set; }

    public void Set(Guid tenantId)
    {
        if (TenantId is { } current && current != tenantId)
            throw new InvalidOperationException("Le locataire d'une portée ne peut pas changer.");
        TenantId = tenantId;
    }
}

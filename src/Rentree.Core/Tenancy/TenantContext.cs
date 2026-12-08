namespace Rentree.Core.Tenancy;

/// <summary>
/// Tenant of the current request or message. It is set exactly once, from the signed link
/// (candidate), the Graph subscription (webhook) or the message envelope (worker).
/// Until it is set, EF Core global query filters return no rows: we fail closed.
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

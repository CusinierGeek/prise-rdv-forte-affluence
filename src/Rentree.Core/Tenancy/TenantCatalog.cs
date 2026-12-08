using System.Collections.Frozen;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Rentree.Core.Data;
using Rentree.Core.Domain;

namespace Rentree.Core.Tenancy;

/// <summary>
/// Configuration des locataires en mémoire (quelques milliers de lignes au plus), rafraîchie chaque minute.
/// Lue à chaque requête (limitation de débit, résolution des conflits Outlook, couleurs) sans toucher la base.
/// </summary>
public sealed class TenantCatalog(IServiceScopeFactory scopes)
{
    private volatile FrozenDictionary<Guid, Tenant> _byId = FrozenDictionary<Guid, Tenant>.Empty;

    public Tenant? Find(Guid id) => _byId.GetValueOrDefault(id);

    public async Task<Tenant?> GetAsync(Guid id, CancellationToken ct = default)
    {
        if (_byId.TryGetValue(id, out var t)) return t;
        await RefreshAsync(ct);
        return Find(id);
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RentreeDb>();
        var all = await db.Tenants.AsNoTracking().ToListAsync(ct);
        _byId = all.ToFrozenDictionary(t => t.Id);
    }
}

public sealed class TenantCatalogRefresher(TenantCatalog catalog) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try { await catalog.RefreshAsync(ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { /* on garde la dernière version connue */ }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}

using System.Collections.Frozen;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Rentree.Core.Data;
using Rentree.Core.Domain;

namespace Rentree.Core.Tenancy;

/// <summary>
/// In-memory tenant configuration (a few thousand rows at most), refreshed every minute.
/// Read on every request (rate limiting, Outlook conflict resolution, colors) without touching the database.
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
            catch (Exception) when (!ct.IsCancellationRequested) { /* keep the last known version */ }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}

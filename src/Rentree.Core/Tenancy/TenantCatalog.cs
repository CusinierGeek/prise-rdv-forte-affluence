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
    /// <summary>A miss reloads the catalog at most this often: links of a deleted tenant must not hammer the database.</summary>
    private static readonly TimeSpan MissRefreshInterval = TimeSpan.FromSeconds(10);

    private volatile FrozenDictionary<Guid, Tenant> _byId = FrozenDictionary<Guid, Tenant>.Empty;
    private readonly SemaphoreSlim _missGate = new(1, 1);
    private long _lastRefreshMs = long.MinValue / 2;

    public Tenant? Find(Guid id) => _byId.GetValueOrDefault(id);

    public async Task<Tenant?> GetAsync(Guid id, CancellationToken ct = default)
    {
        if (_byId.TryGetValue(id, out var t)) return t;
        if (!RefreshDue()) return null;
        // One refresh at a time: concurrent misses wait for it instead of each reloading the table.
        await _missGate.WaitAsync(ct);
        try
        {
            if (!_byId.ContainsKey(id) && RefreshDue()) await RefreshAsync(ct);
        }
        finally { _missGate.Release(); }
        return Find(id);
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RentreeDb>();
        var all = await db.Tenants.AsNoTracking().ToListAsync(ct);
        _byId = all.ToFrozenDictionary(t => t.Id);
        Interlocked.Exchange(ref _lastRefreshMs, Environment.TickCount64);
    }

    private bool RefreshDue() =>
        Environment.TickCount64 - Interlocked.Read(ref _lastRefreshMs) >= MissRefreshInterval.TotalMilliseconds;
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

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Rentree.Core.Data;
using Rentree.Core.Domain;

namespace Rentree.Core.Messaging;

/// <summary>Permet à l'API de réveiller le répartiteur dès qu'une transaction a écrit dans l'outbox.</summary>
public sealed class OutboxSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Notify()
    {
        if (_signal.CurrentCount == 0)
        {
            try { _signal.Release(); } catch (SemaphoreFullException) { }
        }
    }

    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}

/// <summary>
/// Lit l'outbox par lots avec FOR UPDATE SKIP LOCKED : plusieurs instances peuvent tourner en parallèle
/// sans se marcher dessus. Livraison « au moins une fois » : les gestionnaires sont idempotents.
/// </summary>
public sealed class OutboxDispatcher(IServiceScopeFactory scopes, IMessageBus bus, OutboxSignal signal, ILogger<OutboxDispatcher> log)
    : BackgroundService
{
    private const int BatchSize = 200;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var sent = await DispatchBatchAsync(ct);
                if (sent < BatchSize) await signal.WaitAsync(TimeSpan.FromMilliseconds(500), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                log.LogError(ex, "Échec du répartiteur d'outbox");
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    public async Task<int> DispatchBatchAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RentreeDb>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var pending = await db.Outbox
            .FromSql($"""
                SELECT * FROM "Outbox" WHERE "DispatchedAt" IS NULL
                ORDER BY "Id" LIMIT {BatchSize} FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(ct);
        if (pending.Count == 0) return 0;

        await bus.PublishAsync(pending.Select(ToEnvelope).ToList(), ct);
        var now = DateTimeOffset.UtcNow;
        foreach (var m in pending) m.DispatchedAt = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return pending.Count;
    }

    private static Envelope ToEnvelope(OutboxMessage m) => new(m.MessageId, m.Type, m.TenantId, m.SessionKey, m.Payload);
}

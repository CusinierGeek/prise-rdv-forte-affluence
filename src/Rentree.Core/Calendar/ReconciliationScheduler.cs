using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Rentree.Core.Data;
using Rentree.Core.Messaging;

namespace Rentree.Core.Calendar;

public sealed class ReconciliationOptions
{
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>
/// Planifie une réconciliation par intervieweur, en passant par l'outbox : elle s'exécute donc dans la même
/// session que les webhooks et les créations d'entrevues, sans jamais se chevaucher avec eux.
/// En production, une seule instance la déclenche (tâche planifiée Container Apps) ; ici, un minuteur suffit.
/// </summary>
public sealed class ReconciliationScheduler(IServiceScopeFactory scopes, OutboxSignal signal, IOptions<ReconciliationOptions> options, ILogger<ReconciliationScheduler> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(options.Value.Interval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try { log.LogInformation("{Count} réconciliations planifiées", await ScheduleAllAsync(ct)); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogError(ex, "Échec de la planification des réconciliations"); }
        }
    }

    public async Task<int> ScheduleAllAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RentreeDb>();
        var now = DateTimeOffset.UtcNow;

        // Horizon : de maintenant jusqu'à la dernière plage future de chaque intervieweur.
        var targets = await db.Slots.IgnoreQueryFilters()
            .Where(s => s.EndsAt > now)
            .GroupBy(s => new { s.TenantId, s.InterviewerId })
            .Select(g => new { g.Key.TenantId, g.Key.InterviewerId, To = g.Max(s => s.EndsAt) })
            .ToListAsync(ct);

        foreach (var t in targets)
        {
            db.Outbox.Add(Outbox.Message(t.TenantId, ReconcileCalendarHandler.MessageType,
                SessionKeys.Interviewer(t.TenantId, t.InterviewerId), new ReconcileCalendar(t.InterviewerId, now, t.To)));
        }
        await db.SaveChangesAsync(ct);
        signal.Notify();
        return targets.Count;
    }
}

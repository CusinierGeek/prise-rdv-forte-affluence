using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Rentree.Core.Messaging;

/// <summary>Courriels et SMS. En production : Azure Communication Services (gabarits par locataire et par langue).</summary>
public interface INotifier
{
    Task SendAsync(Guid tenantId, Notify notification, CancellationToken ct);
}

public sealed class FakeNotifier(ILogger<FakeNotifier> log) : INotifier
{
    public ConcurrentQueue<(Guid TenantId, Notify Notification)> Sent { get; } = new();

    public Task SendAsync(Guid tenantId, Notify notification, CancellationToken ct)
    {
        Sent.Enqueue((tenantId, notification));
        log.LogInformation("Courriel « {Template} » → {To}", notification.Template, notification.To);
        return Task.CompletedTask;
    }
}

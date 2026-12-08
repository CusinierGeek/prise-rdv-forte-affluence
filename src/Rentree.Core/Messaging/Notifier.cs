using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Rentree.Core.Messaging;

/// <summary>Emails and SMS. In production: Azure Communication Services (templates per tenant and language).</summary>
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

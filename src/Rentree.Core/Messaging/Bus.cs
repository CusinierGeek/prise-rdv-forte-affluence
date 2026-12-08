using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rentree.Core.Tenancy;

namespace Rentree.Core.Messaging;

public interface IMessageBus
{
    Task PublishAsync(IReadOnlyList<Envelope> messages, CancellationToken ct);
    Task ScheduleAsync(Envelope message, DateTimeOffset at, CancellationToken ct);
}

public interface IMessageHandler
{
    string Type { get; }
    Task HandleAsync(Envelope message, CancellationToken ct);
}

/// <summary>
/// Exécute un message dans sa propre portée DI, avec le locataire de l'enveloppe.
/// Commun aux deux transports (mémoire et Azure Service Bus).
/// </summary>
public sealed class MessageDispatcher(IServiceScopeFactory scopes, ILogger<MessageDispatcher> log)
{
    public async Task DispatchAsync(Envelope message, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Set(message.TenantId);
        var handler = scope.ServiceProvider.GetServices<IMessageHandler>().FirstOrDefault(h => h.Type == message.Type)
            ?? throw new InvalidOperationException($"Aucun gestionnaire pour « {message.Type} ».");
        using var _ = log.BeginScope(new Dictionary<string, object>
        {
            ["TenantId"] = message.TenantId, ["MessageId"] = message.MessageId, ["MessageType"] = message.Type,
        });
        await handler.HandleAsync(message, ct);
    }
}

using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Rentree.Core.Messaging;

public sealed class ServiceBusOptions
{
    /// <summary>Espace de noms complet, ex. « rentree-prod.servicebus.windows.net » (identité managée, pas de secret).</summary>
    public string? FullyQualifiedNamespace { get; set; }
    /// <summary>Chaîne de connexion : uniquement pour l'émulateur local.</summary>
    public string? ConnectionString { get; set; }
    /// <summary>File créée avec RequiresSession = true, détection des doublons et MaxDeliveryCount = 6.</summary>
    public string QueueName { get; set; } = "integrations";
    public int MaxConcurrentSessions { get; set; } = 64;
}

/// <summary>
/// Transport de production. SessionId = SessionKey (ordre par intervieweur), MessageId = identifiant
/// de l'outbox (la détection des doublons de Service Bus absorbe une republication de l'outbox).
/// </summary>
public sealed class ServiceBusBus(ServiceBusClient client, IOptions<ServiceBusOptions> options) : IMessageBus, IAsyncDisposable
{
    private readonly ServiceBusSender _sender = client.CreateSender(options.Value.QueueName);

    public async Task PublishAsync(IReadOnlyList<Envelope> messages, CancellationToken ct)
    {
        // Plusieurs lots si nécessaire, en conservant l'ordre de l'outbox.
        var queue = new Queue<ServiceBusMessage>(messages.Select(m => ToMessage(m)));
        while (queue.Count > 0)
        {
            using var batch = await _sender.CreateMessageBatchAsync(ct);
            while (queue.Count > 0 && batch.TryAddMessage(queue.Peek())) queue.Dequeue();
            if (batch.Count == 0) throw new InvalidOperationException("Message trop volumineux pour Service Bus.");
            await _sender.SendMessagesAsync(batch, ct);
        }
    }

    public Task ScheduleAsync(Envelope message, DateTimeOffset at, CancellationToken ct) =>
        _sender.ScheduleMessageAsync(ToMessage(message, retry: true), at, ct);

    private static ServiceBusMessage ToMessage(Envelope e, bool retry = false) => new(BinaryData.FromString(e.Payload))
    {
        // Un nouvel essai planifié doit échapper à la détection des doublons.
        MessageId = retry ? $"{e.MessageId:N}-{e.Attempt}" : e.MessageId.ToString("N"),
        SessionId = e.SessionKey,
        Subject = e.Type,
        ContentType = "application/json",
        ApplicationProperties = { ["tenantId"] = e.TenantId.ToString(), ["attempt"] = e.Attempt, ["envelopeId"] = e.MessageId.ToString() },
    };

    public ValueTask DisposeAsync() => _sender.DisposeAsync();
}

/// <summary>
/// Consommateur Service Bus (un message à la fois par session). En cas d'échec, le message est abandonné ;
/// Service Bus le relivre puis l'envoie en lettres mortes après MaxDeliveryCount.
/// </summary>
public sealed class ServiceBusConsumer(
    ServiceBusClient client, IMessageBus bus, MessageDispatcher dispatcher,
    IOptions<ServiceBusOptions> options, ILogger<ServiceBusConsumer> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await using var processor = client.CreateSessionProcessor(options.Value.QueueName, new ServiceBusSessionProcessorOptions
        {
            MaxConcurrentSessions = options.Value.MaxConcurrentSessions,
            MaxConcurrentCallsPerSession = 1,
            AutoCompleteMessages = false,
            SessionIdleTimeout = TimeSpan.FromSeconds(2),
        });

        processor.ProcessMessageAsync += async args =>
        {
            var m = args.Message;
            var envelope = new Envelope(
                Guid.Parse((string)m.ApplicationProperties["envelopeId"]), m.Subject,
                Guid.Parse((string)m.ApplicationProperties["tenantId"]), m.SessionId, m.Body.ToString(),
                Convert.ToInt32(m.ApplicationProperties["attempt"]));
            try
            {
                await dispatcher.DispatchAsync(envelope, args.CancellationToken);
                await args.CompleteMessageAsync(m, args.CancellationToken);
            }
            catch (RetryLaterException ex)
            {
                // Planifier une copie puis compléter l'original : la session n'est pas bloquée pendant l'attente.
                await bus.ScheduleAsync(envelope with { Attempt = envelope.Attempt + 1 }, DateTimeOffset.UtcNow + ex.Delay, args.CancellationToken);
                await args.CompleteMessageAsync(m, args.CancellationToken);
            }
        };
        processor.ProcessErrorAsync += args =>
        {
            log.LogError(args.Exception, "Erreur Service Bus ({Source})", args.ErrorSource);
            return Task.CompletedTask;
        };

        await processor.StartProcessingAsync(ct);
        try { await Task.Delay(Timeout.Infinite, ct); }
        catch (OperationCanceledException) { }
        await processor.StopProcessingAsync(CancellationToken.None);
    }
}

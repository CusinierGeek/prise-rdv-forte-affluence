using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Rentree.Core.Messaging;

public sealed class ServiceBusOptions
{
    /// <summary>Fully qualified namespace, e.g. "rentree-prod.servicebus.windows.net" (managed identity, no secret).</summary>
    public string? FullyQualifiedNamespace { get; set; }
    /// <summary>Connection string: local emulator only.</summary>
    public string? ConnectionString { get; set; }
    /// <summary>Queue created with RequiresSession = true, duplicate detection and MaxDeliveryCount = 6.</summary>
    public string QueueName { get; set; } = "integrations";
    public int MaxConcurrentSessions { get; set; } = 64;
}

/// <summary>
/// Production transport. SessionId = SessionKey (per-interviewer ordering), MessageId = outbox identifier
/// (Service Bus duplicate detection absorbs an outbox republish).
/// </summary>
public sealed class ServiceBusBus(ServiceBusClient client, IOptions<ServiceBusOptions> options) : IMessageBus, IAsyncDisposable
{
    private readonly ServiceBusSender _sender = client.CreateSender(options.Value.QueueName);

    public async Task PublishAsync(IReadOnlyList<Envelope> messages, CancellationToken ct)
    {
        // Several batches if needed, preserving outbox order.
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
        // A scheduled retry must escape duplicate detection.
        MessageId = retry ? $"{e.MessageId:N}-{e.Attempt}" : e.MessageId.ToString("N"),
        SessionId = e.SessionKey,
        Subject = e.Type,
        ContentType = "application/json",
        ApplicationProperties = { ["tenantId"] = e.TenantId.ToString(), ["attempt"] = e.Attempt, ["envelopeId"] = e.MessageId.ToString() },
    };

    public ValueTask DisposeAsync() => _sender.DisposeAsync();
}

/// <summary>
/// Service Bus consumer (one message at a time per session). On failure the message is abandoned;
/// Service Bus redelivers it, then dead-letters it after MaxDeliveryCount.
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
                // Schedule a copy then complete the original: the session is not blocked while waiting.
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

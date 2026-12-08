using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Rentree.Core.Messaging;

/// <summary>
/// Transport local, sans dépendance : N partitions traitées chacune en série.
/// Une même SessionKey tombe toujours dans la même partition, ce qui reproduit la garantie
/// des sessions Azure Service Bus (un seul message à la fois par intervieweur).
/// </summary>
public sealed class InMemoryBus : BackgroundService, IMessageBus
{
    private const int MaxAttempts = 6;
    private readonly Channel<Envelope>[] _partitions;
    private readonly MessageDispatcher _dispatcher;
    private readonly ILogger<InMemoryBus> _log;
    private long _inFlight;

    public ConcurrentQueue<(Envelope Message, string Error)> DeadLetters { get; } = new();
    public long InFlight => Interlocked.Read(ref _inFlight);

    public InMemoryBus(MessageDispatcher dispatcher, ILogger<InMemoryBus> log, int partitions = 16)
    {
        _dispatcher = dispatcher;
        _log = log;
        _partitions = Enumerable.Range(0, partitions).Select(_ => Channel.CreateUnbounded<Envelope>()).ToArray();
    }

    public async Task PublishAsync(IReadOnlyList<Envelope> messages, CancellationToken ct)
    {
        foreach (var m in messages)
        {
            Interlocked.Increment(ref _inFlight);
            await PartitionOf(m).Writer.WriteAsync(m, ct);
        }
    }

    public Task ScheduleAsync(Envelope message, DateTimeOffset at, CancellationToken ct)
    {
        Interlocked.Increment(ref _inFlight);
        _ = Task.Run(async () =>
        {
            var delay = at - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero) await Task.Delay(delay);
            await PartitionOf(message).Writer.WriteAsync(message);
        });
        return Task.CompletedTask;
    }

    protected override Task ExecuteAsync(CancellationToken ct) =>
        Task.WhenAll(_partitions.Select(p => Task.Run(() => RunPartition(p, ct), ct)));

    private async Task RunPartition(Channel<Envelope> partition, CancellationToken ct)
    {
        await foreach (var message in partition.Reader.ReadAllAsync(ct))
        {
            try
            {
                await _dispatcher.DispatchAsync(message, ct);
            }
            catch (RetryLaterException ex)
            {
                _log.LogInformation("{Type} reporté de {Delay} : {Reason}", message.Type, ex.Delay, ex.Message);
                await ScheduleAsync(message with { Attempt = message.Attempt + 1 }, DateTimeOffset.UtcNow + ex.Delay, ct);
            }
            catch (Exception ex) when (message.Attempt + 1 < MaxAttempts && !ct.IsCancellationRequested)
            {
                var backoff = TimeSpan.FromMilliseconds(200 * Math.Pow(2, message.Attempt));
                _log.LogWarning(ex, "{Type} en échec (tentative {Attempt}), nouvel essai dans {Backoff}", message.Type, message.Attempt + 1, backoff);
                await ScheduleAsync(message with { Attempt = message.Attempt + 1 }, DateTimeOffset.UtcNow + backoff, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogError(ex, "{Type} envoyé en file de lettres mortes", message.Type);
                DeadLetters.Enqueue((message, ex.Message));
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    private Channel<Envelope> PartitionOf(Envelope m) =>
        _partitions[(int)((uint)StableHash(m.SessionKey) % (uint)_partitions.Length)];

    private static int StableHash(string s)
    {
        unchecked
        {
            var h = (int)2166136261;
            foreach (var c in s) h = (h ^ c) * 16777619;
            return h;
        }
    }
}

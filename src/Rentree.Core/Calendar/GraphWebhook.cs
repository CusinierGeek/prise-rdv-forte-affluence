using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Rentree.Core.Data;
using Rentree.Core.Messaging;

namespace Rentree.Core.Calendar;

/// <summary>Shape of a Microsoft Graph change notification (useful subset).</summary>
public sealed record GraphNotification(string SubscriptionId, string? ClientState, string ChangeType, string Resource, GraphResourceData? ResourceData);
public sealed record GraphResourceData(string? Id);
public sealed record GraphNotificationBatch(List<GraphNotification> Value);

/// <summary>
/// The webhook does almost nothing, by design: Graph requires a fast response and redelivers otherwise.
/// Authenticate (per-subscription clientState), write to the outbox, reply 202.
/// The real work happens in the interviewer's session.
/// </summary>
public sealed class GraphWebhookIngest(RentreeDb db, OutboxSignal signal, ILogger<GraphWebhookIngest> log)
{
    public async Task<(int Accepted, int Rejected)> IngestAsync(IReadOnlyList<GraphNotification> notifications, CancellationToken ct)
    {
        var ids = notifications.Select(n => n.SubscriptionId).Distinct().ToList();
        var subs = await db.CalendarSubscriptions.AsNoTracking().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);

        int accepted = 0, rejected = 0;
        foreach (var n in notifications)
        {
            if (!subs.TryGetValue(n.SubscriptionId, out var sub) || !SameSecret(sub.ClientState, n.ClientState))
            {
                rejected++;
                log.LogWarning("Graph notification rejected (subscription {Subscription})", n.SubscriptionId);
                continue;
            }
            var eventId = n.ResourceData?.Id ?? n.Resource.Split('/', StringSplitOptions.RemoveEmptyEntries).Last();
            db.Outbox.Add(Outbox.Message(sub.TenantId, MessageTypes.CalendarChanged,
                SessionKeys.Interviewer(sub.TenantId, sub.InterviewerId),
                new CalendarChanged(sub.InterviewerId, eventId, n.ChangeType)));
            accepted++;
        }

        if (accepted > 0)
        {
            await db.SaveChangesAsync(ct);
            signal.Notify();
        }
        return (accepted, rejected);
    }

    private static bool SameSecret(string expected, string? actual) =>
        actual is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));
}

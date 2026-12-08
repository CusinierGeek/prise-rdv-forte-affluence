using Rentree.Core.Calendar;

namespace Rentree.Api;

public static class GraphWebhookEndpoint
{
    /// <summary>
    /// Notification URL for Microsoft Graph subscriptions (/subscriptions, resource users/{id}/events).
    /// 1) Validation: Graph sends ?validationToken=… and expects the token back as text/plain within 10 s.
    /// 2) Notifications: authenticate, write to the outbox, reply 202 immediately.
    /// </summary>
    public static void MapGraphWebhook(this IEndpointRouteBuilder app) =>
        app.MapPost("/webhooks/graph", async (HttpRequest req, GraphWebhookIngest ingest, CancellationToken ct) =>
        {
            if (req.Query.TryGetValue("validationToken", out var validation))
                return Results.Text(validation.ToString(), "text/plain");

            var batch = await req.ReadFromJsonAsync<GraphNotificationBatch>(ct);
            if (batch?.Value is not { Count: > 0 }) return Results.BadRequest();
            await ingest.IngestAsync(batch.Value, ct);
            return Results.Accepted();
        });
}

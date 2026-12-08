using Rentree.Core.Calendar;

namespace Rentree.Api;

public static class GraphWebhookEndpoint
{
    /// <summary>
    /// URL de notification des abonnements Microsoft Graph (/subscriptions, ressource users/{id}/events).
    /// 1) Validation : Graph envoie ?validationToken=… et attend le jeton en text/plain, en moins de 10 s.
    /// 2) Notifications : on authentifie, on écrit dans l'outbox, on répond 202 tout de suite.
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

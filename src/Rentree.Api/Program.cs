using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Rentree.Api;
using Rentree.Core;
using Rentree.Core.Data;
using Rentree.Core.Security;
using Rentree.Core.Tenancy;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRentreeCore(builder.Configuration);
// Local : l'API héberge aussi le traitement asynchrone (un seul processus).
// Azure : l'API et le worker sont deux Container Apps qui montent en charge séparément.
if (builder.Configuration.GetValue("Hosting:RunWorkers", true))
    builder.Services.AddRentreeWorkers(builder.Configuration);

builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = (ctx, _) =>
    {
        ctx.HttpContext.Response.Headers.RetryAfter = "1";
        return ValueTask.CompletedTask;
    };
    // Un budget par locataire : une organisation qui envoie 5 000 liens à 9 h ne ralentit pas les 999 autres.
    // Les rafales sont mises en file (QueueLimit) plutôt que rejetées.
    o.AddPolicy("candidate", http =>
    {
        var signer = http.RequestServices.GetRequiredService<LinkSigner>();
        if (signer.TryRead(http.Request.RouteValues["token"] as string, out var link))
        {
            var rps = http.RequestServices.GetRequiredService<TenantCatalog>().Find(link.TenantId)?.RequestsPerSecond ?? 100;
            return RateLimitPartition.GetTokenBucketLimiter($"tenant:{link.TenantId:N}", _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = rps * 2,
                TokensPerPeriod = rps,
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                QueueLimit = rps * 2,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            });
        }
        // Jeton invalide : budget minuscule par adresse IP (énumération, robots).
        return RateLimitPartition.GetFixedWindowLimiter($"ip:{http.Connection.RemoteIpAddress}", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20,
            Window = TimeSpan.FromSeconds(10),
        });
    });
});

var app = builder.Build();

if (app.Configuration.GetValue("Database:MigrateOnStartup", false))
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<RentreeDb>();
    await db.Database.MigrateAsync();
    if (app.Configuration.GetValue("Demo:Enabled", false))
        await DevSeeder.SeedAsync(db, app.Configuration.GetValue("Demo:InterviewersPerTenant", 12));
    await app.Services.GetRequiredService<TenantCatalog>().RefreshAsync();
}

app.UseExceptionHandler();
app.UseRateLimiter();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapCandidateEndpoints();
app.MapGraphWebhook();
if (app.Configuration.GetValue("Demo:Enabled", false)) app.MapDemoEndpoints();

app.Run();

public partial class Program;

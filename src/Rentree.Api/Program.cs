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
// Local: the API also hosts background processing (single process).
// Azure: the API and the worker are two Container Apps that scale independently.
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
    // One budget per tenant: an organization sending 5,000 links at 9 a.m. does not slow down the other 999.
    // Bursts are queued (QueueLimit) rather than rejected.
    o.AddPolicy("candidate", http =>
    {
        var signer = http.RequestServices.GetRequiredService<LinkSigner>();
        if (signer.TryRead(http.Request.RouteValues["token"] as string, out var link))
        {
            var rps = http.RequestServices.GetRequiredService<TenantCatalog>().Find(link.TenantId)?.RequestsPerSecond ?? 100;
            // The budget is part of the key: a changed RequestsPerSecond (or a catalog loaded late) gets a new limiter.
            return RateLimitPartition.GetTokenBucketLimiter($"tenant:{link.TenantId:N}:{rps}", _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = rps * 2,
                TokensPerPeriod = rps,
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                QueueLimit = rps * 2,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            });
        }
        // Invalid token: tiny per-IP budget (enumeration, bots).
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
}

// Load tenant budgets before taking traffic: otherwise the 9 a.m. burst can hit the 100 rps fallback.
try { await app.Services.GetRequiredService<TenantCatalog>().RefreshAsync(); }
catch (Exception ex) { app.Logger.LogWarning(ex, "Tenant catalog not loaded at startup; the background refresher will retry."); }

app.UseExceptionHandler();
app.UseRateLimiter();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapCandidateEndpoints();
app.MapGraphWebhook();
if (app.Configuration.GetValue("Demo:Enabled", false)) app.MapDemoEndpoints();

app.Run();

public partial class Program;

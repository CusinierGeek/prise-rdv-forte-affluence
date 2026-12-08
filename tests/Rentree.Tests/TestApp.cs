using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rentree.Core;
using Rentree.Core.Bookings;
using Rentree.Core.Calendar;
using Rentree.Core.Data;
using Rentree.Core.Domain;
using Rentree.Core.Messaging;
using Rentree.Core.Security;
using Rentree.Core.Tenancy;
using Testcontainers.PostgreSql;

namespace Rentree.Tests;

/// <summary>Un vrai PostgreSQL (Testcontainers) : la concurrence se teste contre le vrai moteur, pas un simulacre.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:17-alpine")
        .WithCommand("-c", "max_connections=400")
        .Build();

    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        await _pg.StartAsync();
        ConnectionString = _pg.GetConnectionString() + ";Maximum Pool Size=300";
        await using var app = TestApp.Build(ConnectionString);
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<RentreeDb>().Database.MigrateAsync();
    }

    public Task DisposeAsync() => _pg.DisposeAsync().AsTask();
}

[CollectionDefinition("pg")]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>;

/// <summary>Une application neuve par test : base vidée et réensemencée, simulateurs remis à zéro.</summary>
public sealed class TestApp : IAsyncDisposable
{
    public required ServiceProvider Services { get; init; }
    public FakeGraphCalendar Graph => Services.GetRequiredService<FakeGraphCalendar>();
    public FakeNotifier Notifier => Services.GetRequiredService<FakeNotifier>();
    public LinkSigner Signer => Services.GetRequiredService<LinkSigner>();

    public static TestApp Build(string connectionString, FakeGraphOptions? graph = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Rentree"] = connectionString,
            ["Links:SigningKey"] = Convert.ToBase64String(new byte[32].Select((_, i) => (byte)i).ToArray()),
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddRentreeCore(config);
        services.AddOptions<ReconciliationOptions>();
        services.AddSingleton<ReconciliationScheduler>();
        services.AddSingleton(graph ?? new FakeGraphOptions { MinLatency = TimeSpan.Zero, MaxLatency = TimeSpan.Zero, MaxWritesPerMailboxPerWindow = 1000 });
        return new TestApp { Services = services.BuildServiceProvider() };
    }

    public static async Task<TestApp> StartAsync(PostgresFixture pg, FakeGraphOptions? graph = null)
    {
        var app = Build(pg.ConnectionString, graph);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RentreeDb>();
        await db.Database.ExecuteSqlRawAsync("""
            TRUNCATE "Bookings", "Slots", "ExternalBusy", "CalendarSubscriptions", "Interviewers", "Campaigns", "Tenants", "Outbox" RESTART IDENTITY CASCADE
            """);
        await DevSeeder.SeedAsync(db, interviewersPerTenant: 2);
        await app.Services.GetRequiredService<TenantCatalog>().RefreshAsync();
        return app;
    }

    public async Task<T> InTenant<T>(Guid tenantId, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Set(tenantId);
        return await work(scope.ServiceProvider);
    }

    public async Task<T> Db<T>(Func<RentreeDb, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<RentreeDb>());
    }

    public async Task<(Tenant Tenant, Campaign Campaign)> TenantAsync(string slug) => await Db(async db =>
    {
        var t = await db.Tenants.SingleAsync(x => x.Slug == slug);
        var c = await db.Campaigns.IgnoreQueryFilters().SingleAsync(x => x.TenantId == t.Id);
        return (t, c);
    });

    public async Task<CandidateLink> CandidateAsync(string slug, string? id = null)
    {
        var (t, c) = await TenantAsync(slug);
        id ??= $"cand-{Guid.NewGuid():N}";
        return new CandidateLink(t.Id, c.Id, id, $"{id}@candidats.example", DateTimeOffset.UtcNow.AddDays(1));
    }

    public Task<List<Slot>> SlotsAsync(Guid tenantId) =>
        Db(db => db.Slots.IgnoreQueryFilters().Include(s => s.Interviewer).Where(s => s.TenantId == tenantId).OrderBy(s => s.StartsAt).ThenBy(s => s.InterviewerId).ToListAsync());

    /// <summary>Rejoue un message tel quel, comme le ferait une livraison « au moins une fois ».</summary>
    public Task DispatchAsync(Envelope e) => Services.GetRequiredService<MessageDispatcher>().DispatchAsync(e, CancellationToken.None);

    public async Task<BookingResult> BookAsync(CandidateLink link, DateTimeOffset startsAt)
    {
        await using var scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<BookingService>().BookAsync(link, startsAt, CancellationToken.None);
    }

    /// <summary>La plage (et son intervieweur) réellement attribuée par la réservation.</summary>
    public Task<Slot> SlotOfAsync(BookingResult result) =>
        Db(db => db.Slots.IgnoreQueryFilters().Include(s => s.Interviewer).SingleAsync(s => s.Id == result.Booking!.SlotId));

    /// <summary>Ne laisse ouvertes que les plages d'un seul intervieweur (scénarios centrés sur un calendrier).</summary>
    public Task OnlyInterviewerAsync(Guid tenantId, Guid interviewerId) =>
        Db(db => db.Slots.IgnoreQueryFilters().Where(s => s.TenantId == tenantId && s.InterviewerId != interviewerId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SlotStatus.Blocked)));

    /// <summary>
    /// Vide l'outbox en exécutant chaque message directement, comme le ferait le worker
    /// (les 429 simulés sont respectés : on attend Retry-After puis on réessaie).
    /// </summary>
    public async Task DrainAsync(TimeSpan? timeout = null)
    {
        var dispatcher = Services.GetRequiredService<MessageDispatcher>();
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        var retry = new List<Envelope>();
        while (DateTime.UtcNow < deadline)
        {
            var batch = await Db(async db =>
            {
                var pending = await db.Outbox.Where(m => m.DispatchedAt == null).OrderBy(m => m.Id).ToListAsync();
                foreach (var m in pending) m.DispatchedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
                return pending.Select(m => new Envelope(m.MessageId, m.Type, m.TenantId, m.SessionKey, m.Payload)).ToList();
            });
            batch.AddRange(retry);
            retry.Clear();
            if (batch.Count == 0) return;

            foreach (var e in batch)
            {
                try { await dispatcher.DispatchAsync(e, CancellationToken.None); }
                // Comme le bus : 429 → replanifié ; toute autre erreur (délai dépassé…) → nouvel essai.
                catch (RetryLaterException) { retry.Add(e); }
                catch (Exception) when (e.Attempt < 10) { retry.Add(e with { Attempt = e.Attempt + 1 }); }
            }
            if (retry.Count > 0) await Task.Delay(100);
        }
        throw new TimeoutException("L'outbox ne s'est pas vidée.");
    }

    public ValueTask DisposeAsync() => Services.DisposeAsync();
}

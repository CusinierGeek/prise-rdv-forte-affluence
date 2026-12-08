using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Rentree.Core.Bookings;
using Rentree.Core.Calendar;
using Rentree.Core.Data;
using Rentree.Core.Messaging;
using Rentree.Core.Security;
using Rentree.Core.Tenancy;

namespace Rentree.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>Ce dont l'API et le worker ont besoin : données, domaine, intégrations.</summary>
    public static IServiceCollection AddRentreeCore(this IServiceCollection s, IConfiguration config)
    {
        var cs = config.GetConnectionString("Rentree") ?? throw new InvalidOperationException("ConnectionStrings:Rentree est requis.");
        // Pas d'EnableRetryOnFailure : rejouer une transaction de réservation à l'aveugle pourrait doubler un effet.
        // Une erreur transitoire remonte au client, qui réessaie ; la réservation est idempotente.
        s.AddDbContext<RentreeDb>(o => o.UseNpgsql(cs));

        s.AddScoped<ITenantContext, TenantContext>();
        s.AddSingleton<TenantCatalog>();
        s.AddHostedService<TenantCatalogRefresher>();
        s.AddOptions<LinkOptions>().Bind(config.GetSection("Links"));
        s.AddSingleton<LinkSigner>();
        s.AddHybridCache();

        s.AddScoped<AvailabilityQuery>();
        s.AddScoped<BookingService>();
        s.AddScoped<AvailabilitySync>();
        s.AddScoped<GraphWebhookIngest>();
        s.AddSingleton<OutboxSignal>();

        // Intégrations externes : simulées ici (adaptateurs réels à brancher derrière les mêmes interfaces).
        var provider = config["Calendar:Provider"] ?? "Fake";
        if (provider != "Fake")
            throw new NotSupportedException("Seul le fournisseur « Fake » est inclus. Voir docs/architecture.md pour l'adaptateur Microsoft Graph.");
        // Le simulateur se règle par configuration (Calendar:Fake:AmbiguousFailureRate, etc.) pour les essais de chaos.
        s.AddSingleton(config.GetSection("Calendar:Fake").Get<FakeGraphOptions>() ?? new FakeGraphOptions());
        s.AddSingleton<FakeGraphCalendar>();
        s.AddSingleton<ICalendarGateway>(sp => sp.GetRequiredService<FakeGraphCalendar>());
        s.AddSingleton<FakeNotifier>();
        s.AddSingleton<INotifier>(sp => sp.GetRequiredService<FakeNotifier>());

        s.AddScoped<IMessageHandler, CreateCalendarEventHandler>();
        s.AddScoped<IMessageHandler, RemoveCalendarEventHandler>();
        s.AddScoped<IMessageHandler, CalendarChangedHandler>();
        s.AddScoped<IMessageHandler, ReconcileCalendarHandler>();
        s.AddScoped<IMessageHandler, NotifyHandler>();
        s.AddSingleton<MessageDispatcher>();
        return s;
    }

    /// <summary>
    /// Traitement asynchrone : répartiteur d'outbox, consommateur du bus, réconciliation.
    /// Messaging:Transport = InMemory (local, un seul processus) ou ServiceBus (Azure, API et worker séparés).
    /// </summary>
    public static IServiceCollection AddRentreeWorkers(this IServiceCollection s, IConfiguration config)
    {
        var transport = config["Messaging:Transport"] ?? "InMemory";
        switch (transport)
        {
            case "InMemory":
                s.AddSingleton<InMemoryBus>();
                s.AddSingleton<IMessageBus>(sp => sp.GetRequiredService<InMemoryBus>());
                s.AddHostedService(sp => sp.GetRequiredService<InMemoryBus>());
                break;
            case "ServiceBus":
                s.AddOptions<ServiceBusOptions>().Bind(config.GetSection("Messaging:ServiceBus"));
                s.AddSingleton(sp =>
                {
                    var o = sp.GetRequiredService<IOptions<ServiceBusOptions>>().Value;
                    return o.ConnectionString is { Length: > 0 }
                        ? new ServiceBusClient(o.ConnectionString)
                        : new ServiceBusClient(o.FullyQualifiedNamespace, new DefaultAzureCredential());
                });
                s.AddSingleton<IMessageBus, ServiceBusBus>();
                s.AddHostedService<ServiceBusConsumer>();
                break;
            default:
                throw new NotSupportedException($"Transport inconnu : {transport}");
        }

        s.AddSingleton<OutboxDispatcher>();
        s.AddHostedService(sp => sp.GetRequiredService<OutboxDispatcher>());
        s.AddOptions<ReconciliationOptions>().Bind(config.GetSection("Reconciliation"));
        s.AddSingleton<ReconciliationScheduler>();
        s.AddHostedService(sp => sp.GetRequiredService<ReconciliationScheduler>());
        return s;
    }
}

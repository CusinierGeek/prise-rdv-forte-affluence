using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Rentree.Core.Bookings;
using Rentree.Core.Calendar;
using Rentree.Core.Data;
using Rentree.Core.Security;

namespace Rentree.Tests;

[Collection("pg")]
public sealed class TenancyAndSecurityTests(PostgresFixture pg)
{
    [Fact]
    public async Task Un_lien_d_une_organisation_ne_peut_pas_reserver_chez_une_autre()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (mine, _) = await app.TenantAsync("college-horizon");
        var (other, otherCampaign) = await app.TenantAsync("sante-boreal");
        var foreignTime = (await app.SlotsAsync(other.Id))[0].StartsAt;
        // Lien valide de l'organisation A qui pointe vers la campagne de B.
        var candidate = (await app.CandidateAsync("college-horizon")) with { CampaignId = otherCampaign.Id };

        var result = await app.BookAsync(candidate, foreignTime);

        Assert.Equal(BookingOutcome.NotFound, result.Outcome);
        Assert.Equal(0, await app.Db(db => db.Slots.IgnoreQueryFilters().SumAsync(s => s.BookedCount)));
    }

    [Fact]
    public async Task Sans_locataire_fixe_les_requetes_ne_voient_rien()
    {
        await using var app = await TestApp.StartAsync(pg);
        Assert.Equal(0, await app.Db(db => db.Slots.CountAsync()));
        Assert.True(await app.Db(db => db.Slots.IgnoreQueryFilters().CountAsync()) > 0);
    }

    [Fact]
    public async Task Un_lien_modifie_ou_expire_est_refuse()
    {
        await using var app = await TestApp.StartAsync(pg);
        var link = await app.CandidateAsync("college-horizon");
        var token = app.Signer.Create(link);

        Assert.True(app.Signer.TryRead(token, out var read));
        Assert.Equal(link.CandidateId, read.CandidateId);

        var parts = token.Split('.');
        var forged = app.Signer.Create(link with { TenantId = Guid.NewGuid() }).Split('.')[1];
        Assert.False(app.Signer.TryRead($"{parts[0]}.{forged}.{parts[2]}", out _));
        Assert.False(app.Signer.TryRead(app.Signer.Create(link with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }), out _));
        Assert.False(app.Signer.TryRead("n'importe.quoi.du-tout", out _));
    }

    [Fact]
    public async Task Une_notification_Graph_avec_un_mauvais_clientState_est_rejetee()
    {
        await using var app = await TestApp.StartAsync(pg);
        var sub = await app.Db(db => db.CalendarSubscriptions.FirstAsync());
        await using var scope = app.Services.CreateAsyncScope();
        var ingest = scope.ServiceProvider.GetRequiredService<GraphWebhookIngest>();

        var (accepted, rejected) = await ingest.IngestAsync(
        [
            new GraphNotification(sub.Id, "mauvais-secret", "created", "Users/x/Events/1", new GraphResourceData("1")),
            new GraphNotification("abonnement-inconnu", sub.ClientState, "created", "Users/x/Events/2", new GraphResourceData("2")),
            new GraphNotification(sub.Id, sub.ClientState, "created", "Users/x/Events/3", new GraphResourceData("3")),
        ], CancellationToken.None);

        Assert.Equal((1, 2), (accepted, rejected));
        Assert.Equal(1, await app.Db(db => db.Outbox.CountAsync()));
    }
}

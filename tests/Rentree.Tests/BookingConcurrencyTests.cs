using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Rentree.Core.Bookings;

namespace Rentree.Tests;

/// <summary>Les données de test ont 2 intervieweurs par organisation : 2 places à chaque heure.</summary>
[Collection("pg")]
public sealed class BookingConcurrencyTests(PostgresFixture pg)
{
    [Fact]
    public async Task Deux_cents_candidats_a_la_meme_heure_exactement_autant_de_gagnants_que_de_places()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (tenant, _) = await app.TenantAsync("college-horizon");
        var nineAm = (await app.SlotsAsync(tenant.Id))[0].StartsAt;
        var candidates = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => app.CandidateAsync("college-horizon")));

        var results = await Task.WhenAll(candidates.Select(c => Task.Run(() => app.BookAsync(c, nineAm))));

        var winners = results.Where(r => r.Outcome == BookingOutcome.Booked).ToList();
        Assert.Equal(2, winners.Count);
        Assert.Equal(2, winners.Select(w => w.Booking!.SlotId).Distinct().Count()); // deux intervieweurs différents
        Assert.Equal(198, results.Count(r => r.Outcome == BookingOutcome.SlotTaken));
        Assert.All(results.Where(r => r.Outcome == BookingOutcome.SlotTaken), r =>
        {
            Assert.NotEmpty(r.Alternatives);
            Assert.DoesNotContain(r.Alternatives, a => a.StartsAt == nineAm);
        });
        var slots = await app.Db(db => db.Slots.IgnoreQueryFilters().Where(s => s.TenantId == tenant.Id && s.StartsAt == nineAm).ToListAsync());
        Assert.All(slots, s => Assert.Equal(1, s.BookedCount));
    }

    [Fact]
    public async Task Plages_de_groupe_la_capacite_n_est_jamais_depassee()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (tenant, _) = await app.TenantAsync("college-horizon");
        var nineAm = (await app.SlotsAsync(tenant.Id))[0].StartsAt;
        await app.Db(db => db.Slots.IgnoreQueryFilters().Where(s => s.TenantId == tenant.Id && s.StartsAt == nineAm)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Capacity, 3)));
        var candidates = await Task.WhenAll(Enumerable.Range(0, 60).Select(_ => app.CandidateAsync("college-horizon")));

        var results = await Task.WhenAll(candidates.Select(c => Task.Run(() => app.BookAsync(c, nineAm))));

        Assert.Equal(6, results.Count(r => r.Outcome == BookingOutcome.Booked));
        var slots = await app.Db(db => db.Slots.IgnoreQueryFilters().Where(s => s.TenantId == tenant.Id && s.StartsAt == nineAm).ToListAsync());
        Assert.All(slots, s => Assert.Equal(3, s.BookedCount));
    }

    [Fact]
    public async Task Le_meme_candidat_qui_clique_partout_en_meme_temps_obtient_une_seule_reservation()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (tenant, _) = await app.TenantAsync("college-horizon");
        var times = (await app.SlotsAsync(tenant.Id)).Select(s => s.StartsAt).Distinct().Take(20).ToList();
        var candidate = await app.CandidateAsync("college-horizon");

        var results = await Task.WhenAll(times.Select(t => Task.Run(() => app.BookAsync(candidate, t))));

        Assert.Single(results, r => r.Outcome == BookingOutcome.Booked);
        Assert.All(results, r => Assert.Contains(r.Outcome, new[] { BookingOutcome.Booked, BookingOutcome.AlreadyBooked }));
        var bookingId = results.Single(r => r.Outcome == BookingOutcome.Booked).Booking!.Id;
        Assert.All(results.Where(r => r.Outcome == BookingOutcome.AlreadyBooked), r => Assert.Equal(bookingId, r.Booking!.Id));
        // Les incréments des requêtes perdantes ont été annulés par le rollback.
        Assert.Equal(1, await app.Db(db => db.Slots.IgnoreQueryFilters().Where(s => s.TenantId == tenant.Id).SumAsync(s => s.BookedCount)));
    }

    [Fact]
    public async Task Deux_annulations_simultanees_ne_liberent_la_place_qu_une_fois()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (tenant, _) = await app.TenantAsync("college-horizon");
        var nineAm = (await app.SlotsAsync(tenant.Id))[0].StartsAt;
        var a = await app.CandidateAsync("college-horizon");
        var b = await app.CandidateAsync("college-horizon");
        await app.BookAsync(a, nineAm);
        await app.BookAsync(b, nineAm);

        var cancels = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() =>
            app.InTenant(tenant.Id, sp => sp.GetRequiredService<BookingService>().CancelAsync(a, CancellationToken.None)))));

        Assert.Single(cancels, ok => ok);
        Assert.Equal(1, await app.Db(db => db.Slots.IgnoreQueryFilters().Where(s => s.TenantId == tenant.Id).SumAsync(s => s.BookedCount)));
        Assert.Equal(BookingOutcome.Booked, (await app.BookAsync(a, nineAm)).Outcome);
    }
}

[Collection("pg")]
public sealed class FirstAvailableTests(PostgresFixture pg)
{
    [Fact]
    public async Task Premiere_place_libre_remplit_toute_la_campagne_sans_aucun_conflit()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (tenant, _) = await app.TenantAsync("college-horizon");
        var capacity = (await app.SlotsAsync(tenant.Id)).Count; // 120 places
        var candidates = await Task.WhenAll(Enumerable.Range(0, capacity + 30).Select(_ => app.CandidateAsync("college-horizon")));

        var results = await Task.WhenAll(candidates.Select(c => Task.Run(async () =>
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<BookingService>()
                .BookFirstAvailableAsync(c, DateTimeOffset.MinValue, CancellationToken.None);
        })));

        Assert.Equal(capacity, results.Count(r => r.Outcome == BookingOutcome.Booked));
        Assert.Equal(30, results.Count(r => r.Outcome == BookingOutcome.SlotTaken));
        Assert.Equal(0, await app.Db(db => db.Slots.IgnoreQueryFilters().CountAsync(s => s.TenantId == tenant.Id && s.BookedCount != 1)));
    }
}

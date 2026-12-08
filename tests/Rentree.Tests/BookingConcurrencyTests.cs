using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Rentree.Core.Bookings;

namespace Rentree.Tests;

/// <summary>Test data has 2 interviewers per organization: 2 spots at each time.</summary>
[Collection("pg")]
public sealed class BookingConcurrencyTests(PostgresFixture pg)
{
    [Fact]
    public async Task Two_hundred_candidates_at_the_same_time_exactly_as_many_winners_as_spots()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (tenant, _) = await app.TenantAsync("college-horizon");
        var nineAm = (await app.SlotsAsync(tenant.Id))[0].StartsAt;
        var candidates = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => app.CandidateAsync("college-horizon")));

        var results = await Task.WhenAll(candidates.Select(c => Task.Run(() => app.BookAsync(c, nineAm))));

        var winners = results.Where(r => r.Outcome == BookingOutcome.Booked).ToList();
        Assert.Equal(2, winners.Count);
        Assert.Equal(2, winners.Select(w => w.Booking!.SlotId).Distinct().Count()); // two different interviewers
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
    public async Task Group_slots_capacity_is_never_exceeded()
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
    public async Task Same_candidate_clicking_everywhere_at_once_gets_a_single_booking()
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
        // The losing requests' increments were undone by the rollback.
        Assert.Equal(1, await app.Db(db => db.Slots.IgnoreQueryFilters().Where(s => s.TenantId == tenant.Id).SumAsync(s => s.BookedCount)));
    }

    [Fact]
    public async Task Two_simultaneous_cancellations_free_the_spot_only_once()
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
    public async Task First_available_fills_the_whole_campaign_without_any_conflict()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (tenant, _) = await app.TenantAsync("college-horizon");
        var capacity = (await app.SlotsAsync(tenant.Id)).Count; // 120 spots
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

    [Fact]
    public async Task Times_already_past_are_neither_listed_nor_bookable()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (tenant, campaign) = await app.TenantAsync("college-horizon");
        var first = (await app.SlotsAsync(tenant.Id))[0];
        var past = DateTimeOffset.UtcNow.AddDays(-1);
        await app.Db(db => db.Slots.IgnoreQueryFilters().Where(s => s.TenantId == tenant.Id && s.StartsAt == first.StartsAt)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.StartsAt, past).SetProperty(s => s.EndsAt, past.AddMinutes(30))));

        var times = await app.InTenant(tenant.Id, sp => sp.GetRequiredService<AvailabilityQuery>().OpenTimesAsync(campaign.Id, CancellationToken.None).AsTask());
        Assert.DoesNotContain(times, t => t.StartsAt <= DateTimeOffset.UtcNow);

        var booked = await app.BookAsync(await app.CandidateAsync("college-horizon"), past);
        Assert.Equal(BookingOutcome.NotFound, booked.Outcome);

        // First available from a past instant: the first FUTURE time.
        var candidate = await app.CandidateAsync("college-horizon");
        var firstFree = await app.InTenant(tenant.Id, sp => sp.GetRequiredService<BookingService>()
            .BookFirstAvailableAsync(candidate, past.AddHours(-1), CancellationToken.None));
        Assert.Equal(BookingOutcome.Booked, firstFree.Outcome);
        Assert.True(firstFree.Booking!.StartsAt > DateTimeOffset.UtcNow);
    }
}

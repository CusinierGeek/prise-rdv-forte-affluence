using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Rentree.Core.Bookings;
using Rentree.Core.Calendar;
using Rentree.Core.Domain;
using Rentree.Core.Messaging;

namespace Rentree.Tests;

/// <summary>
/// "The Teams invitation goes out only once" and "the Exchange calendar has the last word".
/// Data: 2 interviewers per organization; at a given time, the 1st booking goes to iv01.
/// Collège Horizon: ReassignThenAsk. Santé Boréal: AskCandidate.
/// </summary>
[Collection("pg")]
public sealed class OutlookSyncTests(PostgresFixture pg)
{
    // ---------- The Teams invitation goes out only once ----------

    [Fact]
    public async Task A_booking_sends_exactly_one_Teams_invitation()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (slot, candidate) = await BookFirstAsync(app, "college-horizon");

        await app.DrainAsync();

        var interview = Assert.Single(app.Graph.Events(slot.Interviewer!.Mailbox));
        Assert.NotNull(interview.JoinUrl);
        Assert.Equal(1, app.Graph.InvitationsSent);
        Assert.Equal(CalendarSyncStatus.Synced, (await BookingAsync(app)).CalendarSync);
        // The platform email is an acknowledgment, not a second invitation.
        Assert.Single(app.Notifier.Sent, n => n.Notification.To == candidate.Email && n.Notification.Template == "spot-held");
    }

    [Fact]
    public async Task Lost_response_after_creation_the_retry_does_not_resend_the_invitation()
    {
        // Every creation succeeds at Exchange, but the HTTP response is lost (timeout).
        await using var app = await TestApp.StartAsync(pg, NoLatency(ambiguous: 1.0));
        var (slot, _) = await BookFirstAsync(app, "college-horizon");

        await app.DrainAsync();

        Assert.True(app.Graph.AmbiguousFailures >= 1);
        Assert.Equal(1, app.Graph.InvitationsSent);
        Assert.Equal(0, app.Graph.DuplicateInvitations);
        Assert.Equal(CalendarSyncStatus.Synced, (await BookingAsync(app)).CalendarSync);
        Assert.Single(app.Graph.Events(slot.Interviewer!.Mailbox));
    }

    [Fact]
    public async Task Message_delivered_several_times_in_parallel_single_invitation()
    {
        await using var app = await TestApp.StartAsync(pg);
        await BookFirstAsync(app, "college-horizon");
        var outbox = await app.Db(db => db.Outbox.SingleAsync(m => m.Type == MessageTypes.CreateCalendarEvent));
        var envelope = new Envelope(outbox.MessageId, outbox.Type, outbox.TenantId, outbox.SessionKey, outbox.Payload);

        // At-least-once delivery: the same message, several times (sequentially, as within a session).
        for (var i = 0; i < 5; i++) await app.DispatchAsync(envelope);

        Assert.Equal(1, app.Graph.InvitationsSent);
    }

    [Fact]
    public async Task Graph_429s_delay_invitations_without_losing_or_duplicating_any()
    {
        await using var app = await TestApp.StartAsync(pg, new FakeGraphOptions
        {
            MinLatency = TimeSpan.Zero, MaxLatency = TimeSpan.Zero, MaxWritesPerMailboxPerWindow = 2,
            Window = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromMilliseconds(300),
        });
        var (tenant, _) = await app.TenantAsync("college-horizon");
        var first = (await app.SlotsAsync(tenant.Id))[0];
        await app.OnlyInterviewerAsync(tenant.Id, first.InterviewerId);
        var times = (await app.SlotsAsync(tenant.Id)).Select(s => s.StartsAt).Distinct().Take(8).ToList();
        foreach (var t in times) await app.BookAsync(await app.CandidateAsync("college-horizon"), t);

        await app.DrainAsync();

        Assert.True(app.Graph.ThrottledCount > 0, "the scenario must trigger 429s");
        Assert.Equal(8, app.Graph.InvitationsSent);
        Assert.Equal(0, app.Graph.DuplicateInvitations);
    }

    [Fact]
    public async Task Candidate_cancellation_sends_a_single_cancellation()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (_, candidate) = await BookFirstAsync(app, "college-horizon");
        await app.DrainAsync();

        await app.InTenant(candidate.TenantId, sp => sp.GetRequiredService<BookingService>().CancelAsync(candidate, CancellationToken.None));
        await app.DrainAsync();

        Assert.Equal((1, 1), (app.Graph.InvitationsSent, app.Graph.CancellationsSent));
        Assert.Equal(0, app.Graph.CountEvents(CalendarConventions.IsOwn));
    }

    // ---------- The Exchange calendar has the last word ----------

    [Fact]
    public async Task Outlook_meeting_over_an_interview_reassigns_it_to_a_free_colleague_at_the_same_time()
    {
        await using var app = await TestApp.StartAsync(pg); // ReassignThenAsk
        var (slot, _) = await BookFirstAsync(app, "college-horizon");
        await app.DrainAsync();

        await AddMeetingFromOutlookAsync(app, slot, minutes: 30);
        await app.DrainAsync();

        var booking = await BookingAsync(app);
        Assert.Equal(BookingStatus.Confirmed, booking.Status);
        var newSlot = await app.Db(db => db.Slots.IgnoreQueryFilters().Include(s => s.Interviewer).SingleAsync(s => s.Id == booking.SlotId));
        Assert.Equal(slot.StartsAt, newSlot.StartsAt);                 // same time for the candidate
        Assert.NotEqual(slot.InterviewerId, newSlot.InterviewerId);    // another interviewer
        Assert.DoesNotContain(app.Graph.Events(slot.Interviewer!.Mailbox), CalendarConventions.IsOwn);
        Assert.Single(app.Graph.Events(newSlot.Interviewer!.Mailbox));
        Assert.Equal((2, 1), (app.Graph.InvitationsSent, app.Graph.CancellationsSent)); // cancellation + new invitation
        Assert.Equal(0, app.Graph.DuplicateInvitations); // never two valid invitations at the same time
        Assert.Equal(SlotStatus.Blocked, (await SlotAsync(app, slot.Id)).Status);
        Assert.Equal(0, (await SlotAsync(app, slot.Id)).BookedCount);
    }

    [Fact]
    public async Task Outlook_meeting_and_no_free_colleague_the_candidate_picks_another_time()
    {
        await using var app = await TestApp.StartAsync(pg); // ReassignThenAsk, but everyone is busy at 9 a.m.
        var (tenant, _) = await app.TenantAsync("college-horizon");
        var nineAm = (await app.SlotsAsync(tenant.Id))[0].StartsAt;
        var first = await app.BookAsync(await app.CandidateAsync("college-horizon"), nineAm);
        await app.BookAsync(await app.CandidateAsync("college-horizon"), nineAm);
        await app.DrainAsync();
        var slot = await app.SlotOfAsync(first);

        await AddMeetingFromOutlookAsync(app, slot, minutes: 30);
        await app.DrainAsync();

        var moved = await app.Db(db => db.Bookings.IgnoreQueryFilters().SingleAsync(b => b.Id == first.Booking!.Id));
        Assert.Equal(BookingStatus.NeedsReschedule, moved.Status);
        var mail = Assert.Single(app.Notifier.Sent, n => n.Notification.Template == "interview-needs-rescheduling");
        Assert.True(app.Signer.TryRead(mail.Notification.Data["token"], out _));
    }

    [Fact]
    public async Task AskCandidate_policy_the_candidate_chooses_even_if_a_colleague_is_free()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (slot, candidate) = await BookFirstAsync(app, "sante-boreal");
        await app.DrainAsync();

        await AddMeetingFromOutlookAsync(app, slot, minutes: 30);
        await app.DrainAsync();

        Assert.Equal(BookingStatus.NeedsReschedule, (await BookingAsync(app)).Status);
        Assert.Equal(0, app.Graph.CountEvents(CalendarConventions.IsOwn));
        // With the link received, they take a spot again (same time, the other interviewer is free).
        var rebooked = await app.BookAsync(candidate, slot.StartsAt);
        Assert.Equal(BookingOutcome.Booked, rebooked.Outcome);
        Assert.NotEqual(slot.Id, rebooked.Booking!.SlotId);
    }

    [Fact]
    public async Task Meeting_added_before_the_invitation_and_webhook_not_yet_arrived_no_invitation_to_the_busy_interviewer()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (slot, _) = await BookFirstAsync(app, "college-horizon");
        // The interviewer blocks time in Outlook right after the booking; the Graph notification has not arrived yet.
        app.Graph.AddMeetingFromOutlook(slot.Interviewer!.Mailbox, slot.StartsAt, slot.EndsAt, "Urgence");

        await app.DrainAsync();

        Assert.DoesNotContain(app.Graph.Events(slot.Interviewer.Mailbox), CalendarConventions.IsOwn); // nothing sent to them
        Assert.Equal(1, app.Graph.InvitationsSent);                                                  // just one, at the colleague's
        Assert.Equal(0, app.Graph.CancellationsSent);
        var booking = await BookingAsync(app);
        Assert.NotEqual(slot.Id, booking.SlotId);
    }

    [Fact]
    public async Task Interviewer_deletes_the_interview_in_Outlook_the_booking_is_reassigned()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (slot, _) = await BookFirstAsync(app, "college-horizon");
        await app.DrainAsync();
        var interview = Assert.Single(app.Graph.Events(slot.Interviewer!.Mailbox));

        app.Graph.DeleteFromOutlook(slot.Interviewer.Mailbox, interview.Id); // Exchange sends the cancellation itself
        await NotifyAsync(app, slot, interview.Id, "deleted");
        await app.DrainAsync();

        var booking = await BookingAsync(app);
        Assert.Equal(BookingStatus.Confirmed, booking.Status);
        Assert.NotEqual(slot.Id, booking.SlotId);
        Assert.Equal(SlotStatus.Withdrawn, (await SlotAsync(app, slot.Id)).Status); // their slot is not offered again
        Assert.Equal(2, app.Graph.InvitationsSent);
        Assert.Equal(0, app.Graph.CancellationsSent); // we cancelled nothing: Exchange did
    }

    [Fact]
    public async Task Meeting_deleted_in_Outlook_the_slot_becomes_available_again()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (tenant, _) = await app.TenantAsync("college-horizon");
        var slot = (await app.SlotsAsync(tenant.Id))[0];
        var ev = await AddMeetingFromOutlookAsync(app, slot, minutes: 30);
        await app.DrainAsync();
        Assert.Equal(SlotStatus.Blocked, (await SlotAsync(app, slot.Id)).Status);

        app.Graph.DeleteFromOutlook(slot.Interviewer!.Mailbox, ev.Id);
        await NotifyAsync(app, slot, ev.Id, "deleted");
        await app.DrainAsync();

        Assert.Equal(SlotStatus.Open, (await SlotAsync(app, slot.Id)).Status);
    }

    [Fact]
    public async Task Lost_webhook_reconciliation_catches_up()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (slot, _) = await BookFirstAsync(app, "college-horizon");
        await app.DrainAsync();
        // Meeting added in Outlook over the interview, but the Graph notification never arrives.
        app.Graph.AddMeetingFromOutlook(slot.Interviewer!.Mailbox, slot.StartsAt, slot.EndsAt, "Rencontre");

        await app.Services.GetRequiredService<ReconciliationScheduler>().ScheduleAllAsync(CancellationToken.None);
        await app.DrainAsync();

        Assert.Equal(SlotStatus.Blocked, (await SlotAsync(app, slot.Id)).Status);
        Assert.NotEqual(slot.Id, (await BookingAsync(app)).SlotId); // reassigned
    }

    [Fact]
    public async Task Slot_of_an_interview_deleted_in_Outlook_stays_withdrawn_after_reconciliation()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (slot, _) = await BookFirstAsync(app, "college-horizon");
        await app.DrainAsync();
        var interview = Assert.Single(app.Graph.Events(slot.Interviewer!.Mailbox));
        app.Graph.DeleteFromOutlook(slot.Interviewer.Mailbox, interview.Id);
        await NotifyAsync(app, slot, interview.Id, "deleted");
        await app.DrainAsync();

        // No Outlook meeting backs the withdrawal: reconciliation must not take it for a stale block.
        await app.Services.GetRequiredService<ReconciliationScheduler>().ScheduleAllAsync(CancellationToken.None);
        await app.DrainAsync();

        Assert.Equal(SlotStatus.Withdrawn, (await SlotAsync(app, slot.Id)).Status);
    }

    [Fact]
    public async Task Interview_moved_in_Outlook_to_another_of_the_interviewer_slots_the_booking_follows()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (slot, _) = await BookFirstAsync(app, "college-horizon");
        await app.DrainAsync();
        var interview = Assert.Single(app.Graph.Events(slot.Interviewer!.Mailbox));
        var later = (await app.SlotsAsync(slot.TenantId)).First(s => s.InterviewerId == slot.InterviewerId && s.StartsAt > slot.StartsAt);

        app.Graph.MoveInOutlook(slot.Interviewer.Mailbox, interview.Id, later.StartsAt, later.EndsAt); // Exchange updates the candidate
        await NotifyAsync(app, slot, interview.Id, "updated");
        await app.DrainAsync();

        var booking = await BookingAsync(app);
        Assert.Equal(BookingStatus.Confirmed, booking.Status);
        Assert.Equal(later.Id, booking.SlotId);
        Assert.Equal(interview.Id, booking.CalendarEventId);           // same Outlook event
        Assert.Equal(0, (await SlotAsync(app, slot.Id)).BookedCount);
        Assert.Equal(SlotStatus.Open, (await SlotAsync(app, slot.Id)).Status);
        Assert.Equal(1, (await SlotAsync(app, later.Id)).BookedCount);
        Assert.Equal((1, 0), (app.Graph.InvitationsSent, app.Graph.CancellationsSent));
    }

    [Fact]
    public async Task Interview_moved_in_Outlook_to_a_time_not_offered_is_resolved_like_a_conflict()
    {
        await using var app = await TestApp.StartAsync(pg); // ReassignThenAsk
        var (slot, _) = await BookFirstAsync(app, "college-horizon");
        await app.DrainAsync();
        var interview = Assert.Single(app.Graph.Events(slot.Interviewer!.Mailbox));

        app.Graph.MoveInOutlook(slot.Interviewer.Mailbox, interview.Id, slot.StartsAt.AddMinutes(7), slot.EndsAt.AddMinutes(7));
        await NotifyAsync(app, slot, interview.Id, "updated");
        await app.DrainAsync();

        var booking = await BookingAsync(app);
        Assert.Equal(BookingStatus.Confirmed, booking.Status);
        var newSlot = await SlotAsync(app, booking.SlotId);
        Assert.Equal(slot.StartsAt, newSlot.StartsAt);                    // the booked time, with a colleague
        Assert.NotEqual(slot.InterviewerId, newSlot.InterviewerId);
        Assert.DoesNotContain(app.Graph.Events(slot.Interviewer.Mailbox), CalendarConventions.IsOwn); // moved event cancelled
        Assert.Equal((2, 1), (app.Graph.InvitationsSent, app.Graph.CancellationsSent));
        Assert.Equal(SlotStatus.Withdrawn, (await SlotAsync(app, slot.Id)).Status);
        Assert.Equal(0, (await SlotAsync(app, slot.Id)).BookedCount);
    }

    [Fact]
    public async Task Cancellation_racing_an_Outlook_reassignment_keeps_every_slot_counter_exact()
    {
        await using var app = await TestApp.StartAsync(pg); // ReassignThenAsk
        var (tenant, _) = await app.TenantAsync("college-horizon");
        var slots = await app.SlotsAsync(tenant.Id);
        var times = slots.Select(s => s.StartsAt).Distinct().Take(12).ToList();

        foreach (var time in times)
        {
            var candidate = await app.CandidateAsync("college-horizon");
            var slot = await app.SlotOfAsync(await app.BookAsync(candidate, time));
            await app.DrainAsync();

            // The candidate cancels while the interviewer's Outlook meeting moves the booking to the colleague.
            await Task.WhenAll(
                Task.Run(() => app.InTenant(candidate.TenantId, sp => sp.GetRequiredService<BookingService>().CancelAsync(candidate, CancellationToken.None))),
                Task.Run(async () => { await AddMeetingFromOutlookAsync(app, slot, minutes: 30); await app.DrainAsync(); }));
            await app.DrainAsync();
        }

        var mismatches = await app.Db(db => db.Slots.IgnoreQueryFilters().Where(s => s.TenantId == tenant.Id)
            .CountAsync(s => s.BookedCount != db.Bookings.IgnoreQueryFilters().Count(b => b.SlotId == s.Id && b.Status == BookingStatus.Confirmed)));
        Assert.Equal(0, mismatches);
        Assert.Equal(0, await app.Db(db => db.Bookings.IgnoreQueryFilters().CountAsync(b => b.Status == BookingStatus.Confirmed)));
    }

    // ---------- helpers ----------

    private static FakeGraphOptions NoLatency(double ambiguous = 0) => new()
    {
        MinLatency = TimeSpan.Zero, MaxLatency = TimeSpan.Zero, MaxWritesPerMailboxPerWindow = 1000, AmbiguousFailureRate = ambiguous,
    };

    private static async Task<(Slot Slot, Rentree.Core.Security.CandidateLink Candidate)> BookFirstAsync(TestApp app, string tenantSlug)
    {
        var (tenant, _) = await app.TenantAsync(tenantSlug);
        var candidate = await app.CandidateAsync(tenantSlug);
        var result = await app.BookAsync(candidate, (await app.SlotsAsync(tenant.Id))[0].StartsAt);
        return (await app.SlotOfAsync(result), candidate);
    }

    private static Task<Booking> BookingAsync(TestApp app) => app.Db(db => db.Bookings.IgnoreQueryFilters().SingleAsync());

    private static Task<Slot> SlotAsync(TestApp app, Guid id) => app.Db(db => db.Slots.IgnoreQueryFilters().SingleAsync(s => s.Id == id));

    private static async Task<CalendarEvent> AddMeetingFromOutlookAsync(TestApp app, Slot slot, int minutes)
    {
        var ev = app.Graph.AddMeetingFromOutlook(slot.Interviewer!.Mailbox, slot.StartsAt, slot.StartsAt.AddMinutes(minutes), "Comité");
        await NotifyAsync(app, slot, ev.Id, "created");
        return ev;
    }

    private static async Task NotifyAsync(TestApp app, Slot slot, string eventId, string change)
    {
        var sub = await app.Db(db => db.CalendarSubscriptions.SingleAsync(s => s.InterviewerId == slot.InterviewerId));
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<GraphWebhookIngest>().IngestAsync(
            [new GraphNotification(sub.Id, sub.ClientState, change, $"Users/{slot.Interviewer!.Mailbox}/Events/{eventId}", new GraphResourceData(eventId))],
            CancellationToken.None);
    }
}

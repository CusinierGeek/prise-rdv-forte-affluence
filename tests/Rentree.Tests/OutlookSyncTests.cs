using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Rentree.Core.Bookings;
using Rentree.Core.Calendar;
using Rentree.Core.Domain;
using Rentree.Core.Messaging;

namespace Rentree.Tests;

/// <summary>
/// « L'invitation Teams ne part qu'une fois » et « l'agenda Exchange a le dernier mot ».
/// Données : 2 intervieweurs par organisation ; à une même heure, la 1re réservation va à iv01.
/// Collège Horizon : ReassignThenAsk. Santé Boréal : AskCandidate.
/// </summary>
[Collection("pg")]
public sealed class OutlookSyncTests(PostgresFixture pg)
{
    // ---------- L'invitation Teams ne part qu'une fois ----------

    [Fact]
    public async Task Une_reservation_envoie_exactement_une_invitation_Teams()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (slot, candidate) = await BookFirstAsync(app, "college-horizon");

        await app.DrainAsync();

        var interview = Assert.Single(app.Graph.Events(slot.Interviewer!.Mailbox));
        Assert.NotNull(interview.JoinUrl);
        Assert.Equal(1, app.Graph.InvitationsSent);
        Assert.Equal(CalendarSyncStatus.Synced, (await BookingAsync(app)).CalendarSync);
        // Le courriel de la plateforme est un accusé de réception, pas une seconde invitation.
        Assert.Single(app.Notifier.Sent, n => n.Notification.To == candidate.Email && n.Notification.Template == "place-retenue");
    }

    [Fact]
    public async Task Reponse_perdue_apres_creation_le_nouvel_essai_ne_renvoie_pas_l_invitation()
    {
        // Chaque création aboutit chez Exchange, mais la réponse HTTP se perd (délai dépassé).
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
    public async Task Message_livre_plusieurs_fois_en_parallele_une_seule_invitation()
    {
        await using var app = await TestApp.StartAsync(pg);
        await BookFirstAsync(app, "college-horizon");
        var outbox = await app.Db(db => db.Outbox.SingleAsync(m => m.Type == MessageTypes.CreateCalendarEvent));
        var envelope = new Envelope(outbox.MessageId, outbox.Type, outbox.TenantId, outbox.SessionKey, outbox.Payload);

        // Livraison au moins une fois : le même message, plusieurs fois (en série, comme dans une session).
        for (var i = 0; i < 5; i++) await app.DispatchAsync(envelope);

        Assert.Equal(1, app.Graph.InvitationsSent);
    }

    [Fact]
    public async Task Les_429_de_Graph_retardent_les_invitations_sans_en_perdre_ni_en_dupliquer()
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

        Assert.True(app.Graph.ThrottledCount > 0, "le scénario doit provoquer des 429");
        Assert.Equal(8, app.Graph.InvitationsSent);
        Assert.Equal(0, app.Graph.DuplicateInvitations);
    }

    [Fact]
    public async Task Annulation_par_le_candidat_une_seule_annulation_envoyee()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (_, candidate) = await BookFirstAsync(app, "college-horizon");
        await app.DrainAsync();

        await app.InTenant(candidate.TenantId, sp => sp.GetRequiredService<BookingService>().CancelAsync(candidate, CancellationToken.None));
        await app.DrainAsync();

        Assert.Equal((1, 1), (app.Graph.InvitationsSent, app.Graph.CancellationsSent));
        Assert.Equal(0, app.Graph.CountEvents(CalendarConventions.IsOwn));
    }

    // ---------- L'agenda Exchange a le dernier mot ----------

    [Fact]
    public async Task Rencontre_Outlook_sur_une_entrevue_reattribuee_a_un_collegue_libre_a_la_meme_heure()
    {
        await using var app = await TestApp.StartAsync(pg); // ReassignThenAsk
        var (slot, _) = await BookFirstAsync(app, "college-horizon");
        await app.DrainAsync();

        await AddMeetingFromOutlookAsync(app, slot, minutes: 30);
        await app.DrainAsync();

        var booking = await BookingAsync(app);
        Assert.Equal(BookingStatus.Confirmed, booking.Status);
        var newSlot = await app.Db(db => db.Slots.IgnoreQueryFilters().Include(s => s.Interviewer).SingleAsync(s => s.Id == booking.SlotId));
        Assert.Equal(slot.StartsAt, newSlot.StartsAt);                 // même heure pour le candidat
        Assert.NotEqual(slot.InterviewerId, newSlot.InterviewerId);    // autre intervieweur
        Assert.DoesNotContain(app.Graph.Events(slot.Interviewer!.Mailbox), CalendarConventions.IsOwn);
        Assert.Single(app.Graph.Events(newSlot.Interviewer!.Mailbox));
        Assert.Equal((2, 1), (app.Graph.InvitationsSent, app.Graph.CancellationsSent)); // annulation + nouvelle invitation
        Assert.Equal(0, app.Graph.DuplicateInvitations); // jamais deux invitations valides en même temps
        Assert.Equal(SlotStatus.Blocked, (await SlotAsync(app, slot.Id)).Status);
        Assert.Equal(0, (await SlotAsync(app, slot.Id)).BookedCount);
    }

    [Fact]
    public async Task Rencontre_Outlook_et_aucun_collegue_libre_le_candidat_choisit_une_autre_heure()
    {
        await using var app = await TestApp.StartAsync(pg); // ReassignThenAsk, mais tout le monde est pris à 9 h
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
        var mail = Assert.Single(app.Notifier.Sent, n => n.Notification.Template == "entrevue-a-replanifier");
        Assert.True(app.Signer.TryRead(mail.Notification.Data["token"], out _));
    }

    [Fact]
    public async Task Politique_AskCandidate_le_candidat_choisit_meme_si_un_collegue_est_libre()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (slot, candidate) = await BookFirstAsync(app, "sante-boreal");
        await app.DrainAsync();

        await AddMeetingFromOutlookAsync(app, slot, minutes: 30);
        await app.DrainAsync();

        Assert.Equal(BookingStatus.NeedsReschedule, (await BookingAsync(app)).Status);
        Assert.Equal(0, app.Graph.CountEvents(CalendarConventions.IsOwn));
        // Avec le lien reçu, il reprend une place (même heure, l'autre intervieweur est libre).
        var rebooked = await app.BookAsync(candidate, slot.StartsAt);
        Assert.Equal(BookingOutcome.Booked, rebooked.Outcome);
        Assert.NotEqual(slot.Id, rebooked.Booking!.SlotId);
    }

    [Fact]
    public async Task Rencontre_ajoutee_avant_l_invitation_et_webhook_pas_encore_arrive_aucune_invitation_chez_l_intervieweur_occupe()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (slot, _) = await BookFirstAsync(app, "college-horizon");
        // L'intervieweur se bloque dans Outlook juste après la réservation ; la notification Graph n'est pas encore là.
        app.Graph.AddMeetingFromOutlook(slot.Interviewer!.Mailbox, slot.StartsAt, slot.EndsAt, "Urgence");

        await app.DrainAsync();

        Assert.DoesNotContain(app.Graph.Events(slot.Interviewer.Mailbox), CalendarConventions.IsOwn); // rien envoyé chez lui
        Assert.Equal(1, app.Graph.InvitationsSent);                                                  // une seule, chez le collègue
        Assert.Equal(0, app.Graph.CancellationsSent);
        var booking = await BookingAsync(app);
        Assert.NotEqual(slot.Id, booking.SlotId);
    }

    [Fact]
    public async Task L_intervieweur_supprime_l_entrevue_dans_Outlook_la_reservation_est_reattribuee()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (slot, _) = await BookFirstAsync(app, "college-horizon");
        await app.DrainAsync();
        var interview = Assert.Single(app.Graph.Events(slot.Interviewer!.Mailbox));

        app.Graph.DeleteFromOutlook(slot.Interviewer.Mailbox, interview.Id); // Exchange envoie lui-même l'annulation
        await NotifyAsync(app, slot, interview.Id, "deleted");
        await app.DrainAsync();

        var booking = await BookingAsync(app);
        Assert.Equal(BookingStatus.Confirmed, booking.Status);
        Assert.NotEqual(slot.Id, booking.SlotId);
        Assert.Equal(SlotStatus.Blocked, (await SlotAsync(app, slot.Id)).Status); // on ne repropose pas sa plage
        Assert.Equal(2, app.Graph.InvitationsSent);
        Assert.Equal(0, app.Graph.CancellationsSent); // nous n'avons rien annulé : Exchange l'a fait
    }

    [Fact]
    public async Task Rencontre_supprimee_dans_Outlook_la_plage_redevient_disponible()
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
    public async Task Webhook_perdu_la_reconciliation_rattrape_l_ecart()
    {
        await using var app = await TestApp.StartAsync(pg);
        var (slot, _) = await BookFirstAsync(app, "college-horizon");
        await app.DrainAsync();
        // Rencontre ajoutée dans Outlook par-dessus l'entrevue, mais la notification Graph n'arrive jamais.
        app.Graph.AddMeetingFromOutlook(slot.Interviewer!.Mailbox, slot.StartsAt, slot.EndsAt, "Rencontre");

        await app.Services.GetRequiredService<ReconciliationScheduler>().ScheduleAllAsync(CancellationToken.None);
        await app.DrainAsync();

        Assert.Equal(SlotStatus.Blocked, (await SlotAsync(app, slot.Id)).Status);
        Assert.NotEqual(slot.Id, (await BookingAsync(app)).SlotId); // réattribuée
    }

    // ---------- outils ----------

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

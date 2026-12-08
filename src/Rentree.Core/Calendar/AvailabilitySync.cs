using Microsoft.EntityFrameworkCore;
using Rentree.Core.Bookings;
using Rentree.Core.Data;
using Rentree.Core.Domain;
using Rentree.Core.Messaging;
using Rentree.Core.Security;
using Rentree.Core.Tenancy;

namespace Rentree.Core.Calendar;

/// <summary>
/// "The Exchange calendar has the last word." Our database is a cache of availability; Exchange is the truth.
/// Always runs in the interviewer's Service Bus session: never concurrently for the same calendar.
///
/// Principle: we do not "replay" an event, we <b>recompute</b> the state of the affected window from
/// the known facts (Outlook meetings). This is idempotent: a duplicate webhook or the reconciliation
/// produce the same result.
/// </summary>
public sealed class AvailabilitySync(
    RentreeDb db, ITenantContext tenant, TenantCatalog tenants, ICalendarGateway calendar,
    LinkSigner links, AvailabilityQuery availability)
{
    /// <summary>Graph webhook: an event was created, updated or deleted in the calendar.</summary>
    public async Task ApplyChangeAsync(Guid interviewerId, string externalEventId, CancellationToken ct)
    {
        var iv = await db.Interviewers.AsNoTracking().FirstOrDefaultAsync(i => i.Id == interviewerId, ct);
        if (iv is null) return;

        var ev = await calendar.GetEventAsync(iv.Mailbox, externalEventId, ct);

        // 1. One of OUR interviews? Recognized by the stored identifier: if the interviewer deleted it,
        //    the event no longer exists and its extended property can no longer be read.
        var owned = await db.Bookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.CalendarEventId == externalEventId && b.Status == BookingStatus.Confirmed, ct);
        if (owned is not null)
        {
            // The interviewer deleted the interview in Outlook: Exchange already sent the cancellation to the candidate.
            // It has the last word: the slot is withdrawn and the booking is resolved per the tenant's policy.
            if (ev is null) await InterviewRemovedFromOutlookAsync(iv, owned, ct);
            // The interviewer moved the interview in Outlook: Exchange already sent the update to the candidate.
            else await InterviewMovedInOutlookAsync(iv, owned, ev, ct);
            return;
        }
        if (ev is not null && CalendarConventions.IsOwn(ev)) return; // echo of our own creation

        // 2. A personal meeting: update the mirror, then recompute the before/after windows.
        var known = await db.ExternalBusy.FirstOrDefaultAsync(b => b.InterviewerId == iv.Id && b.ExternalEventId == externalEventId, ct);
        var windows = new List<(DateTimeOffset From, DateTimeOffset To)>();
        if (known is not null) windows.Add((known.StartsAt, known.EndsAt));

        if (ev is null)
        {
            if (known is not null) db.ExternalBusy.Remove(known);
        }
        else
        {
            known ??= db.ExternalBusy.Add(new ExternalBusy { TenantId = iv.TenantId, InterviewerId = iv.Id, ExternalEventId = ev.Id }).Entity;
            known.StartsAt = ev.Start;
            known.EndsAt = ev.End;
            windows.Add((ev.Start, ev.End));
        }
        await db.SaveChangesAsync(ct);

        foreach (var (from, to) in windows) await RecomputeAsync(iv, from, to, ct);
    }

    /// <summary>
    /// Re-reads the Exchange calendar over a window and brings the local mirror up to date. Serves as a safety net
    /// (lost webhooks, expired subscription) and as a check right before sending an invitation.
    /// </summary>
    public async Task ReconcileAsync(Guid interviewerId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var iv = await db.Interviewers.AsNoTracking().FirstOrDefaultAsync(i => i.Id == interviewerId, ct);
        if (iv is null) return;

        var remote = (await calendar.ListEventsAsync(iv.Mailbox, from, to, ct))
            .Where(e => !CalendarConventions.IsOwn(e)).ToDictionary(e => e.Id);
        var local = await db.ExternalBusy
            .Where(b => b.InterviewerId == iv.Id && b.StartsAt < to && b.EndsAt > from).ToListAsync(ct);

        foreach (var stale in local.Where(l => !remote.ContainsKey(l.ExternalEventId))) db.ExternalBusy.Remove(stale);
        foreach (var e in remote.Values)
        {
            var row = local.FirstOrDefault(l => l.ExternalEventId == e.Id)
                      ?? db.ExternalBusy.Add(new ExternalBusy { TenantId = iv.TenantId, InterviewerId = iv.Id, ExternalEventId = e.Id }).Entity;
            row.StartsAt = e.Start;
            row.EndsAt = e.End;
        }
        await db.SaveChangesAsync(ct);
        await RecomputeAsync(iv, from, to, ct);
    }

    private async Task RecomputeAsync(Interviewer iv, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var slots = await db.Slots.AsNoTracking()
            .Where(s => s.InterviewerId == iv.Id && s.StartsAt < to && s.EndsAt > from).ToListAsync(ct);
        var busy = await db.ExternalBusy.AsNoTracking()
            .Where(b => b.InterviewerId == iv.Id && b.StartsAt < to && b.EndsAt > from).ToListAsync(ct);

        var touchedCampaigns = new HashSet<Guid>();
        foreach (var slot in slots)
        {
            var shouldBlock = busy.Any(b => b.StartsAt < slot.EndsAt && b.EndsAt > slot.StartsAt);
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            if (shouldBlock)
            {
                // Block first: from here on, no booking can land on this slot.
                var blocked = await db.Slots.Where(s => s.Id == slot.Id && s.Status == SlotStatus.Open)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SlotStatus.Blocked), ct);
                if (blocked == 1) touchedCampaigns.Add(slot.CampaignId);

                // Exchange has the last word: any confirmed booking on a busy slot is resolved,
                // even if the slot was already blocked (pre-invitation check, reconciliation).
                var bookings = await db.Bookings.AsNoTracking()
                    .Where(b => b.SlotId == slot.Id && b.Status == BookingStatus.Confirmed).ToListAsync(ct);
                foreach (var b in bookings) await ResolveAsync(iv, slot, b, cancelOutlookEvent: true, ct);
            }
            else if (await db.Slots.Where(s => s.Id == slot.Id && s.Status == SlotStatus.Blocked)
                         .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SlotStatus.Open), ct) == 1)
            {
                touchedCampaigns.Add(slot.CampaignId);
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        foreach (var c in touchedCampaigns) await availability.InvalidateAsync(c, ct);
    }

    private async Task InterviewRemovedFromOutlookAsync(Interviewer iv, Booking booking, CancellationToken ct)
    {
        var slot = await db.Slots.AsNoTracking().FirstAsync(s => s.Id == booking.SlotId, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Do not offer the slot again: the interviewer just said they will not be there.
        // Withdrawn, not Blocked: no Outlook meeting backs this, and reconciliation reopens Blocked slots without one.
        await db.Slots.Where(s => s.Id == slot.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SlotStatus.Withdrawn), ct);
        await ResolveAsync(iv, slot, booking, cancelOutlookEvent: false, ct); // already cancelled by Exchange
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await availability.InvalidateAsync(slot.CampaignId, ct);
    }

    /// <summary>
    /// The interviewer dragged one of our interviews to another time in Outlook. If they have a free slot of this
    /// campaign at exactly the new time, the booking follows the interview there. Otherwise the new time cannot be
    /// represented: the interview no longer holds at the booked time, so it is handled like a removal, except that
    /// the moved event still exists and must be cancelled (the candidate must not keep two different times).
    /// </summary>
    private async Task InterviewMovedInOutlookAsync(Interviewer iv, Booking booking, CalendarEvent ev, CancellationToken ct)
    {
        var slot = await db.Slots.AsNoTracking().FirstAsync(s => s.Id == booking.SlotId, ct);
        if (ev.Start == slot.StartsAt && ev.End == slot.EndsAt) return; // not moved (echo, title or body change)

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var targetId = await db.Slots.AsNoTracking()
            .Where(s => s.InterviewerId == iv.Id && s.CampaignId == booking.CampaignId && s.StartsAt == ev.Start && s.EndsAt == ev.End)
            .Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
        // Conditional claim: candidates may be booking the same slot right now.
        var claimed = targetId is not null && await db.Slots
            .Where(s => s.Id == targetId && s.Status == SlotStatus.Open && s.BookedCount < s.Capacity)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.BookedCount, s => s.BookedCount + 1), ct) == 1;

        if (claimed)
        {
            // Same Outlook event, same interviewer: only the slot changes. A concurrent cancel wins cleanly.
            var moved = await db.Bookings.Where(b => b.Id == booking.Id && b.Status == BookingStatus.Confirmed && b.SlotId == slot.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.SlotId, targetId!.Value), ct);
            await Release(moved == 1 ? slot.Id : targetId!.Value, ct);
        }
        else
        {
            await db.Slots.Where(s => s.Id == slot.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SlotStatus.Withdrawn), ct);
            await ResolveAsync(iv, slot, booking, cancelOutlookEvent: true, ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await availability.InvalidateAsync(slot.CampaignId, ct);
    }

    /// <summary>
    /// The interview no longer holds with this interviewer. Depending on the tenant: reassign at the same time to a
    /// free colleague (new Teams invitation), otherwise ask the candidate to pick another time.
    /// All transitions are conditional: a concurrent cancellation by the candidate wins cleanly.
    /// </summary>
    private async Task ResolveAsync(Interviewer iv, Slot slot, Booking b, bool cancelOutlookEvent, CancellationToken ct)
    {
        var tenantId = tenant.TenantId!.Value;
        var resolution = (await tenants.GetAsync(tenantId, ct))?.ConflictResolution ?? ConflictResolution.ReassignThenAsk;

        var target = resolution == ConflictResolution.ReassignThenAsk
            ? await SlotClaims.ClaimAsync(db, tenantId, b.CampaignId, slot.StartsAt, firstAvailable: false, excludeInterviewer: iv.Id, ct)
            : null;

        int moved;
        if (target is not null)
        {
            moved = await db.Bookings.Where(x => x.Id == b.Id && x.Status == BookingStatus.Confirmed && x.SlotId == slot.Id)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.SlotId, target.SlotId)
                    .SetProperty(x => x.CalendarEventId, (string?)null)
                    .SetProperty(x => x.CalendarSync, CalendarSyncStatus.Pending), ct);
            if (moved == 0)
            {
                await Release(target.SlotId, ct); // cancelled in the meantime: give back the spot taken for nothing
                return;
            }
            if (!cancelOutlookEvent)
            {
                // The old interview no longer exists (deleted in Outlook): we can invite right away.
                db.Outbox.Add(Outbox.Message(tenantId, MessageTypes.CreateCalendarEvent,
                    SessionKeys.Interviewer(tenantId, target.InterviewerId), new CreateCalendarEvent(b.Id, target.SlotId)));
            }
        }
        else
        {
            moved = await db.Bookings.Where(x => x.Id == b.Id && x.Status == BookingStatus.Confirmed && x.SlotId == slot.Id)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.Status, BookingStatus.NeedsReschedule)
                    .SetProperty(x => x.CalendarEventId, (string?)null)
                    .SetProperty(x => x.CalendarSync, CalendarSyncStatus.Removed), ct);
            if (moved == 0) return;

            var link = links.Create(new CandidateLink(tenantId, b.CampaignId, b.CandidateId, b.CandidateEmail, DateTimeOffset.UtcNow.AddDays(14)));
            db.Outbox.Add(Outbox.Message(tenantId, MessageTypes.Notify, SessionKeys.Notification(tenantId, b.CandidateEmail),
                new Notify(b.CandidateEmail, "interview-needs-rescheduling", new() { ["startsAt"] = slot.StartsAt.ToString("O"), ["token"] = link })));
        }

        await Release(slot.Id, ct);
        if (cancelOutlookEvent)
        {
            // Same session as the creation: always runs after it. The identifier may be unknown
            // (creation in progress or lost response): the handler will find the interview by its key.
            // Reassignment: the new invitation is enqueued by the cancellation, once it is done.
            db.Outbox.Add(Outbox.Message(tenantId, MessageTypes.RemoveCalendarEvent,
                SessionKeys.Interviewer(tenantId, iv.Id), new RemoveCalendarEvent(b.Id, iv.Mailbox, b.CalendarEventId, target?.SlotId)));
        }
    }

    private Task<int> Release(Guid slotId, CancellationToken ct) =>
        db.Slots.Where(s => s.Id == slotId && s.BookedCount > 0)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.BookedCount, s => s.BookedCount - 1), ct);
}

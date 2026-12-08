using Microsoft.EntityFrameworkCore;
using Rentree.Core.Bookings;
using Rentree.Core.Data;
using Rentree.Core.Security;
using Rentree.Core.Tenancy;

namespace Rentree.Api;

public sealed record OrganizationDto(string Name, string PrimaryColor, string Locale);
public sealed record CampaignDto(string Name, string TimeZone, int DurationMinutes);
public sealed record CandidatePageDto(OrganizationDto Organization, CampaignDto Campaign, string Email, BookingView? Booking, IReadOnlyList<TimeOption> Times);
/// <summary>StartsAt : l'heure choisie. FirstAvailable : « la première place libre à partir de StartsAt (ou de maintenant) ».</summary>
public sealed record BookRequest(DateTimeOffset? StartsAt, bool FirstAvailable = false);
public sealed record BookResponse(BookingOutcome Outcome, BookingView? Booking, IReadOnlyList<TimeOption> Alternatives);

/// <summary>
/// Parcours du candidat. Tout part du lien signé : il donne le locataire, la campagne et le candidat,
/// sans session ni compte. Les routes ne prennent jamais d'identifiant de locataire du client.
/// </summary>
public static class CandidateEndpoints
{
    public static void MapCandidateEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/b/{token}").RequireRateLimiting("candidate");

        g.MapGet("", async (string token, LinkSigner signer, ITenantContext tenant, TenantCatalog tenants,
            RentreeDb db, BookingService bookings, AvailabilityQuery availability, CancellationToken ct) =>
        {
            if (!signer.TryRead(token, out var link)) return Results.Problem(statusCode: 401, title: "Lien invalide ou expiré.");
            tenant.Set(link.TenantId);

            var org = await tenants.GetAsync(link.TenantId, ct);
            var campaign = await db.Campaigns.AsNoTracking().FirstOrDefaultAsync(c => c.Id == link.CampaignId, ct);
            if (org is null || campaign is null) return Results.Problem(statusCode: 404, title: "Campagne introuvable.");

            return Results.Ok(new CandidatePageDto(
                new OrganizationDto(org.Name, org.PrimaryColor, org.Locale),
                new CampaignDto(campaign.Name, campaign.TimeZone, campaign.DurationMinutes),
                link.Email,
                await bookings.CurrentAsync(link, ct),
                await availability.OpenTimesAsync(campaign.Id, ct)));
        });

        g.MapPost("/book", async (string token, BookRequest body, LinkSigner signer, BookingService bookings, CancellationToken ct) =>
        {
            if (!signer.TryRead(token, out var link)) return Results.Problem(statusCode: 401, title: "Lien invalide ou expiré.");
            if (body.StartsAt is null && !body.FirstAvailable) return Results.Problem(statusCode: 400, title: "Heure requise.");
            var r = body.FirstAvailable
                ? await bookings.BookFirstAvailableAsync(link, body.StartsAt ?? DateTimeOffset.UtcNow, ct)
                : await bookings.BookAsync(link, body.StartsAt!.Value, ct);
            var dto = new BookResponse(r.Outcome, r.Booking, r.Alternatives);
            return r.Outcome switch
            {
                BookingOutcome.Booked => Results.Json(dto, statusCode: 201),
                BookingOutcome.AlreadyBooked => Results.Ok(dto),
                BookingOutcome.SlotTaken => Results.Conflict(dto),
                _ => Results.Problem(statusCode: 404, title: "Aucune entrevue à cette heure."),
            };
        });

        g.MapPost("/cancel", async (string token, LinkSigner signer, BookingService bookings, CancellationToken ct) =>
        {
            if (!signer.TryRead(token, out var link)) return Results.Problem(statusCode: 401, title: "Lien invalide ou expiré.");
            return await bookings.CancelAsync(link, ct) ? Results.NoContent() : Results.Problem(statusCode: 404, title: "Aucune réservation active.");
        });
    }
}

using calendar_service.Model;

namespace calendar_service.Contracts;

public sealed record OfferResponse(
    string OfferId, int Version, string ProposedBy, DateTime SlotStartUtc,
    int DurationHours, decimal RatePerHour, string Currency, string? Message,
    DateTime CreatedAtUtc, DateTime ExpiresAtUtc)
{
    internal static OfferResponse From(OfferRevision offer) =>
        new(offer.OfferId, offer.Version, offer.ProposedBy, offer.SlotStart, offer.DurationHours,
            offer.RatePerHour, offer.Currency, offer.Message, offer.CreatedAt, offer.ExpiresAt);
}

public sealed record NegotiationResponse(
    string Id, string TaskMasterId, string Status, int CurrentOfferVersion, OfferResponse CurrentOffer,
    DateTime ExpiresAtUtc, DateTime CreatedAtUtc, DateTime UpdatedAtUtc, IReadOnlyList<OfferResponse> Offers)
{
    internal static NegotiationResponse From(Negotiation negotiation)
    {
        var offers = negotiation.Offers.OrderBy(offer => offer.Version).Select(OfferResponse.From).ToArray();
        var current = offers.Single(offer => offer.OfferId == negotiation.CurrentOfferId);
        return new(negotiation.Id, negotiation.TaskMasterId, negotiation.Status, negotiation.CurrentOfferVersion,
            current, negotiation.ExpiresAt, negotiation.CreatedAt, negotiation.UpdatedAt, offers);
    }
}

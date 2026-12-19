using calendar_service.Contracts;
using calendar_service.Filters;
using calendar_service.Model;
using calendar_service.Services;
using calendar_service.Services.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace calendar_service.Controllers;

[ApiController]
[Route("api/negotiations")]
[TypeFilter(typeof(NegotiationHttpFilter), Order = -3001)]
public sealed class NegotiationController(INegotiationService negotiations) : ControllerBase
{
    [HttpPost]
    public async Task<ActionResult<NegotiationResponse>> Create(
        [FromBody] CreateNegotiationRequest request, CancellationToken cancellationToken)
    {
        var bearer = Request.Headers.Authorization.ToString()["Bearer ".Length..].Trim();
        var draft = await negotiations.StartDraftAsync(User.Identity?.Name, bearer,
            new StartNegotiationRequest(request.TaskMasterId, request.SlotStartUtc, request.DurationHours,
                request.RatePerHour, request.Currency, request.ExpiresAtUtc, request.Message),
            cancellationToken);

        // A relative Location resolves correctly through the calendar proxy without rewriting.
        var location = Request.Path.Value?.EndsWith('/') == true ? draft.Id : $"negotiations/{draft.Id}";
        return Created(location, NegotiationResponse.From(draft));
    }

    [HttpGet]
    public async Task<ActionResult<NegotiationResponse[]>> List(CancellationToken cancellationToken)
    {
        var owned = await negotiations.ListForRequesterAsync(User.Identity?.Name, cancellationToken);
        return Ok(owned.Select(NegotiationResponse.From).ToArray());
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<NegotiationResponse>> Get(string id, CancellationToken cancellationToken)
    {
        var owned = await GetOwnedAsync(id, User.Identity?.Name, cancellationToken);
        return Ok(NegotiationResponse.From(owned));
    }

    [HttpPost("{id}/revise")]
    public async Task<ActionResult<NegotiationResponse>> Revise(
        string id, [FromBody] ReviseNegotiationRequest request, CancellationToken cancellationToken)
    {
        var requester = User.Identity?.Name;
        await GetOwnedAsync(id, requester, cancellationToken);
        var updated = await negotiations.ReviseOfferAsync(id, requester, request.ExpectedOfferVersion,
            request.ExpectedStatus, new ProposeOfferRequest(request.SlotStartUtc, request.DurationHours,
                request.RatePerHour, request.Currency, request.ExpiresAtUtc, request.Message), cancellationToken);
        return Ok(NegotiationResponse.From(updated));
    }

    [HttpPost("{id}/decline")]
    public async Task<ActionResult<NegotiationResponse>> Decline(
        string id, [FromBody] NegotiationPrecondition request, CancellationToken cancellationToken)
    {
        var requester = User.Identity?.Name;
        await GetOwnedAsync(id, requester, cancellationToken);
        var updated = await negotiations.DeclineAsync(id, requester, request.ExpectedOfferVersion,
            request.ExpectedStatus, cancellationToken);
        return Ok(NegotiationResponse.From(updated));
    }

    [HttpPost("{id}/cancel")]
    public async Task<ActionResult<NegotiationResponse>> Cancel(
        string id, [FromBody] NegotiationPrecondition request, CancellationToken cancellationToken)
    {
        var requester = User.Identity?.Name;
        await GetOwnedAsync(id, requester, cancellationToken);
        var updated = await negotiations.CancelAsync(id, requester, request.ExpectedOfferVersion,
            request.ExpectedStatus, cancellationToken);
        return Ok(NegotiationResponse.From(updated));
    }

    // Domain reads and decline support both participants; these routes are requester-only.
    private async Task<Negotiation> GetOwnedAsync(string id, string? requester, CancellationToken cancellationToken)
    {
        var negotiation = await negotiations.GetAsync(id, requester, cancellationToken);
        if (!string.Equals(negotiation.RequesterUsername, requester, StringComparison.Ordinal))
            throw new NegotiationDomainException(NegotiationError.UnauthorizedParticipant,
                "The caller is not authorized for this negotiation.");

        return negotiation;
    }
}

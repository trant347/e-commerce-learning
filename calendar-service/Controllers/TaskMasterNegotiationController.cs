using calendar_service.Contracts;
using calendar_service.Filters;
using calendar_service.Services.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace calendar_service.Controllers;

[ApiController]
[Route("api/taskmasters/me/negotiations")]
[TypeFilter(typeof(NegotiationHttpFilter), Order = -3001)]
public sealed class TaskMasterNegotiationController(INegotiationService negotiations) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<NegotiationResponse[]>> List(CancellationToken cancellationToken)
    {
        var visible = await negotiations.ListForTaskMasterAsync(User.Identity?.Name, cancellationToken);
        return Ok(visible.Select(NegotiationResponse.From).ToArray());
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<NegotiationResponse>> Get(string id, CancellationToken cancellationToken)
    {
        var visible = await negotiations.GetForTaskMasterAsync(id, User.Identity?.Name, cancellationToken);
        return Ok(NegotiationResponse.From(visible));
    }

    [HttpPost("{id}/accept")]
    public async Task<ActionResult<NegotiationResponse>> Accept(
        string id, [FromBody] NegotiationPrecondition request, CancellationToken cancellationToken)
    {
        var caller = User.Identity?.Name;
        await negotiations.GetForTaskMasterAsync(id, caller, cancellationToken);
        var updated = await negotiations.AcceptAsync(
            id, caller, request.ExpectedOfferVersion, request.ExpectedStatus, cancellationToken);
        return Ok(NegotiationResponse.From(updated));
    }

    [HttpPost("{id}/decline")]
    public async Task<ActionResult<NegotiationResponse>> Decline(
        string id, [FromBody] NegotiationPrecondition request, CancellationToken cancellationToken)
    {
        var caller = User.Identity?.Name;
        await negotiations.GetForTaskMasterAsync(id, caller, cancellationToken);
        var updated = await negotiations.DeclineAsync(
            id, caller, request.ExpectedOfferVersion, request.ExpectedStatus, cancellationToken);
        return Ok(NegotiationResponse.From(updated));
    }

    [HttpPost("{id}/counter")]
    public async Task<ActionResult<NegotiationResponse>> Counter(
        string id, [FromBody] ReviseNegotiationRequest request, CancellationToken cancellationToken)
    {
        var caller = User.Identity?.Name;
        await negotiations.GetForTaskMasterAsync(id, caller, cancellationToken);
        var updated = await negotiations.CounterOfferAsync(id, caller, request.ExpectedOfferVersion,
            request.ExpectedStatus, new ProposeOfferRequest(request.SlotStartUtc, request.DurationHours,
                request.RatePerHour, request.Currency, request.ExpiresAtUtc, request.Message), cancellationToken);
        return Ok(NegotiationResponse.From(updated));
    }
}

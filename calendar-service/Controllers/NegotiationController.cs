using calendar_service.Contracts;
using calendar_service.Filters;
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
}

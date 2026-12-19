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
}

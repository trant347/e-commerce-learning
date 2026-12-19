using calendar_service.Services;
using calendar_service.Services.Clients;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using MongoDB.Driver;

namespace calendar_service.Filters;

public sealed class NegotiationHttpFilter(ILogger<NegotiationHttpFilter> logger)
    : IAuthorizationFilter, IActionFilter, IExceptionFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var http = context.HttpContext;
        if (http.User.Identity is { IsAuthenticated: true, AuthenticationType: "jwt" } identity
            && !string.IsNullOrWhiteSpace(identity.Name)
            && http.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return;

        http.Response.Headers.WWWAuthenticate = "Bearer";
        context.Result = Error(401, "Unauthenticated", "A valid user bearer token is required.");
    }

    // Run before MVC's built-in model-state filters so binding errors use the negotiation envelope.
    public void OnActionExecuting(ActionExecutingContext context)
    {
        if (!context.ModelState.IsValid)
            context.Result = Error(400, nameof(NegotiationError.ValidationFailed), "The negotiation request is invalid.");
    }

    public void OnActionExecuted(ActionExecutedContext context) { }

    public void OnException(ExceptionContext context)
    {
        if (context.Exception is OperationCanceledException && context.HttpContext.RequestAborted.IsCancellationRequested)
            return;

        context.Result = context.Exception switch
        {
            NegotiationDomainException { Error: NegotiationError.ValidationFailed } ex =>
                Error(400, nameof(NegotiationError.ValidationFailed), ex.Message),
            NegotiationDomainException { Error: NegotiationError.UnauthorizedParticipant } =>
                Error(403, nameof(NegotiationError.UnauthorizedParticipant), "The caller is not authorized for this negotiation."),
            NegotiationDomainException { Error: NegotiationError.NotFound } =>
                Error(404, nameof(NegotiationError.NotFound), "The requested resource could not be found."),
            NegotiationDomainException { Error: NegotiationError.StaleWrite } ex =>
                new ConflictObjectResult(new
                {
                    code = nameof(NegotiationError.StaleWrite),
                    message = ex.Message,
                    currentOfferVersion = ex.CurrentVersion,
                    currentStatus = ex.CurrentStatus
                }),
            NegotiationDomainException { Error: NegotiationError.InvalidTransition
                or NegotiationError.OfferExpired or NegotiationError.SlotUnavailable
                or NegotiationError.OfferLimitReached } ex =>
                Error(409, ex.Error.ToString(), ex.Message),
            TaskMasterDependencyException { IsUnavailable: false } =>
                Error(502, "DependencyFailure", "The TaskMaster service returned an unusable response."),
            TaskMasterDependencyException or MongoConnectionException or MongoExecutionTimeoutException or TimeoutException =>
                Error(503, "DependencyUnavailable", "A negotiation dependency is temporarily unavailable."),
            _ => Error(500, "InternalError", "The server could not process the negotiation request.")
        };
        if (context.Result is ObjectResult { StatusCode: >= 500 } error)
            logger.LogError("Negotiation request failed with HTTP {StatusCode}: {ExceptionType}.",
                error.StatusCode, context.Exception.GetType().Name);
        context.ExceptionHandled = true;
    }

    private static ObjectResult Error(int status, string code, string message) =>
        new(new { code, message }) { StatusCode = status };
}

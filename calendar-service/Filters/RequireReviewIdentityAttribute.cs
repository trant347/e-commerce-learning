using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace calendar_service.Filters
{
    public sealed class RequireReviewIdentityAttribute : Attribute, IAuthorizationFilter
    {
        public void OnAuthorization(AuthorizationFilterContext context)
        {
            var identity = context.HttpContext.User.Identity;
            if (identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(identity.Name))
                context.Result = new UnauthorizedResult();
        }
    }
}

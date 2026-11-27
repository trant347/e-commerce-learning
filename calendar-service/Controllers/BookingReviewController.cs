using System.ComponentModel.DataAnnotations;
using calendar_service.Contracts;
using calendar_service.Filters;
using calendar_service.Services.Contracts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using MongoDB.Bson;

namespace calendar_service.Controllers
{
    [ApiController]
    [RequireReviewIdentity]
    public sealed class BookingReviewController(IBookingReviewService reviews) : ControllerBase
    {
        [HttpPost("api/booking/{bookingId}/review")]
        public async Task<IActionResult> Submit(
            string bookingId,
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] SubmitBookingReviewRequest? request,
            CancellationToken cancellationToken)
        {
            var submission = await reviews.SubmitAsync(bookingId, User.Identity?.Name, request, cancellationToken);
            return submission.Outcome switch
            {
                BookingReviewSubmissionOutcome.Created =>
                    StatusCode(StatusCodes.Status201Created, BookingReviewResponse.From(submission.Review!)),
                BookingReviewSubmissionOutcome.Existing => Ok(BookingReviewResponse.From(submission.Review!)),
                BookingReviewSubmissionOutcome.Invalid =>
                    ValidationProblem(new ValidationProblemDetails(submission.Errors!.ToDictionary())),
                BookingReviewSubmissionOutcome.Unauthenticated => Unauthorized(),
                BookingReviewSubmissionOutcome.Forbidden => StatusCode(StatusCodes.Status403Forbidden),
                BookingReviewSubmissionOutcome.NotFound => NotFound(),
                BookingReviewSubmissionOutcome.Conflict =>
                    Conflict(new { error = "The booking is not eligible for a new review." }),
                _ => throw new InvalidOperationException("Unexpected review submission outcome.")
            };
        }

        [HttpGet("api/taskmasters/{taskMasterId}/reviews")]
        public async Task<IActionResult> List(
            string taskMasterId,
            CancellationToken cancellationToken,
            [FromQuery, Range(1, 1000)] int page = 1,
            [FromQuery, Range(1, 50)] int pageSize = 10)
        {
            if (!ObjectId.TryParse(taskMasterId, out var id))
            {
                ModelState.AddModelError(nameof(taskMasterId), "TaskMaster ID must be a valid ObjectId.");
                return ValidationProblem(ModelState);
            }

            return Ok(await reviews.ListForTaskMasterAsync(id.ToString(), page, pageSize, cancellationToken));
        }
    }
}

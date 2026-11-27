using calendar_service.Contracts;
using calendar_service.Model;

namespace calendar_service.Services.Contracts
{
    public interface IBookingReviewService
    {
        Task<BookingReviewSubmission> SubmitAsync(
            string bookingId,
            string? callerUsername,
            SubmitBookingReviewRequest? request,
            CancellationToken cancellationToken = default);

        Task<TaskMasterReviewsResponse> ListForTaskMasterAsync(
            string taskMasterId, int page, int pageSize, CancellationToken cancellationToken = default);
    }

    public enum BookingReviewSubmissionOutcome
    {
        Created,
        Existing,
        Invalid,
        Unauthenticated,
        Forbidden,
        NotFound,
        Conflict
    }

    public sealed record BookingReviewSubmission(
        BookingReviewSubmissionOutcome Outcome,
        BookingReview? Review = null,
        IReadOnlyDictionary<string, string[]>? Errors = null);
}

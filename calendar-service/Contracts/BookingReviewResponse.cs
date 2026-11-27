using calendar_service.Model;

namespace calendar_service.Contracts
{
    public sealed record BookingReviewResponse(string Id, int Rating, string? Comment, DateTime CreatedAt)
    {
        public static BookingReviewResponse From(BookingReview review) =>
            new(review.Id, review.Rating, review.Comment, review.CreatedAt);
    }

    public sealed record PublicBookingReviewResponse(string Id, int Rating, string? Comment, DateTime CreatedAt);

    public sealed record TaskMasterReviewsResponse(
        IReadOnlyList<PublicBookingReviewResponse> Items,
        int Page,
        int PageSize,
        long TotalCount,
        double? AverageRating);
}

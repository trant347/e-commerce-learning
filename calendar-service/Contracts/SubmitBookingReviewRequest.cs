using System.Text.Json;

namespace calendar_service.Contracts
{
    public sealed class SubmitBookingReviewRequest
    {
        public JsonElement Rating { get; set; }
        public JsonElement Comment { get; set; }
    }
}

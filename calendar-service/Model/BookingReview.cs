namespace calendar_service.Model
{
    public sealed class BookingReview
    {
        public string Id { get; set; } = string.Empty;
        public int Rating { get; set; }
        public string? Comment { get; set; }
        public DateTime CreatedAt { get; set; }
    }
}

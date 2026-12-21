namespace ai_assistant_service.Services.Mcp;

internal sealed class CalendarToolFailure(string code) : Exception
{
    internal string Code => code;

    internal string Answer => code switch
    {
        "UNAUTHORIZED" => "I couldn't verify that you're authorized to access this calendar information.",
        "BOOKING_NOT_FOUND" => "I couldn't find a booking you can access with that ID.",
        "INVALID_BOOKING_ID" => "Please provide a valid booking ID.",
        "NEGOTIATION_NOT_FOUND" => "I couldn't find a negotiation you can access with that ID.",
        "INVALID_NEGOTIATION_ID" => "Please provide a valid negotiation ID.",
        "INVALID_BOOKING_STATUS" => "Please provide a supported booking status or ask for your recent bookings without a status filter.",
        "INVALID_CALENDAR_ARGUMENTS" => "I couldn't complete that calendar lookup. Please rephrase your request.",
        "INVALID_TASKMASTER_ID" => "Please specify which TaskMaster you'd like to check.",
        "INVALID_AVAILABILITY_RANGE" => "Please provide a start and end time with a time zone, at most 31 days apart.",
        _ => UnavailableAnswer
    };

    internal const string UnavailableAnswer = "Calendar information is temporarily unavailable. Please try again shortly.";
}

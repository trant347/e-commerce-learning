using System.Globalization;
using System.Text.Json;

namespace ai_assistant_service.Services.Mcp;

internal static class CalendarMcpArguments
{
    private static readonly string[] TimestampFormats =
        ["yyyy-MM-dd'T'HH:mmzzz", "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"];

    internal static IReadOnlyDictionary<string, JsonElement> ValidateRead(
        IReadOnlyDictionary<string, JsonElement> arguments)
    {
        // Existing reads leave ID, status and range validation to calendar-service.
        if (arguments.Values.Any(value => value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
            throw Invalid();

        return arguments;
    }

    internal static string RequireString(IReadOnlyDictionary<string, JsonElement> arguments, string name)
    {
        if (!arguments.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.String)
            throw Invalid();

        var text = value.GetString()!;
        if (text.Trim().ToLowerInvariant() is "" or "null" or "nil" or "none")
            throw Invalid();

        return text;
    }

    internal static int RequireInteger(
        IReadOnlyDictionary<string, JsonElement> arguments, string name, int min, int max)
    {
        if (!arguments.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var integer) || integer < min || integer > max)
            throw Invalid();

        return integer;
    }

    internal static decimal RequireMoney(
        IReadOnlyDictionary<string, JsonElement> arguments, string name, decimal min, decimal max)
    {
        if (!arguments.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.Number
            || !value.TryGetDecimal(out var amount) || amount <= 0 || amount < min || amount > max
            || !HasExactMoneyPrecision(value.GetRawText()))
            throw Invalid();

        return amount;
    }

    internal static DateTime RequireUtcHour(IReadOnlyDictionary<string, JsonElement> arguments, string name)
    {
        var text = RequireString(arguments, name);
        if (text.EndsWith('Z'))
            text = text[..^1] + "+00:00";

        if (!DateTimeOffset.TryParseExact(text, TimestampFormats, CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var timestamp) || timestamp.UtcTicks % TimeSpan.TicksPerHour != 0)
            throw Invalid();

        return timestamp.UtcDateTime;
    }

    private static bool HasExactMoneyPrecision(ReadOnlySpan<char> number)
    {
        var exponentIndex = number.IndexOfAny('e', 'E');
        var exponent = 0;
        if (exponentIndex >= 0)
        {
            if (!int.TryParse(number[(exponentIndex + 1)..], NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out exponent))
                return false;

            number = number[..exponentIndex];
        }

        var point = number.IndexOf('.');
        var fractionLength = point < 0 ? 0 : number.Length - point - 1;
        ReadOnlySpan<char> digits = point < 0 ? number : string.Concat(number[..point], number[(point + 1)..]);
        var trimmed = digits.TrimEnd('0');
        var scale = (long)fractionLength - exponent - (digits.Length - trimmed.Length);

        // TryGetDecimal alone can round excess digits into an apparently valid amount.
        return scale <= 2 && decimal.TryParse(trimmed.TrimStart('0'), NumberStyles.None,
            CultureInfo.InvariantCulture, out _);
    }

    private static CalendarToolFailure Invalid() => new("INVALID_CALENDAR_ARGUMENTS");
}

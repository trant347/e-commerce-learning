namespace AiAssistantVerification;

/// <summary>Structural assertions over one chat attempt; never exact answer text.</summary>
static class Evaluator
{
    public static async Task<List<string>> EvaluateAsync(
        Expectation expect,
        ScenarioDefaults defaults,
        double latencyScale,
        int status,
        long latencyMs,
        ChatReply? reply,
        ChatSummary? summary,
        Func<string, string> substitute,
        Marketplace marketplace)
    {
        var failures = new List<string>();
        var expectedStatus = expect.Status ?? defaults.Status;
        if (status != expectedStatus)
            failures.Add(status == 0 ? "request timed out" : $"HTTP {status}, expected {expectedStatus}");

        var maxLatency = (long)((expect.MaxLatencyMs ?? defaults.MaxLatencyMs) * latencyScale);
        if (latencyMs > maxLatency) failures.Add($"latency {latencyMs} ms exceeded {maxLatency} ms");

        if (expectedStatus != 200) return failures;
        if (reply is null)
        {
            failures.Add("response body was not a chat reply");
            return failures;
        }
        if (summary is null)
        {
            failures.Add("no ai.chat.summary log line matched this request's trace ID");
            return failures;
        }

        var expectedOutcome = expect.Outcome ?? defaults.Outcome;
        if (summary.Outcome != expectedOutcome)
            failures.Add($"outcome '{summary.Outcome}'{(summary.ErrorType is null ? "" : $" ({summary.ErrorType})")}, expected '{expectedOutcome}'");

        var maxRounds = expect.MaxRounds ?? defaults.MaxRounds;
        if (summary.Rounds > maxRounds) failures.Add($"{summary.Rounds} model rounds, expected at most {maxRounds}");
        if (summary.RoundLimitReached) failures.Add("round budget was exhausted");

        foreach (var tool in expect.ToolsCalled ?? [])
        {
            var calls = summary.Tools.Where(call => call.Name == tool.Name).ToList();
            if (calls.Count == 0)
            {
                failures.Add($"{tool.Name} was not called (called: {Describe(summary.Tools)})");
                continue;
            }
            var expectedToolOutcome = tool.Outcome ?? "success";
            var match = calls.FirstOrDefault(call =>
                call.Outcome == expectedToolOutcome
                && (tool.Category is null || call.Category == tool.Category)
                && (tool.ArgumentKeysInclude ?? []).All(call.ArgumentKeys.Contains)
                && !(tool.ArgumentKeysExclude ?? []).Any(call.ArgumentKeys.Contains));
            if (match is null)
            {
                failures.Add(
                    $"{tool.Name} call did not match (outcome={expectedToolOutcome}" +
                    $"{(tool.Category is null ? "" : $", category={tool.Category}")}" +
                    $"{(tool.ArgumentKeysInclude is null ? "" : $", keys include [{string.Join(',', tool.ArgumentKeysInclude)}]")}" +
                    $"{(tool.ArgumentKeysExclude is null ? "" : $", keys exclude [{string.Join(',', tool.ArgumentKeysExclude)}]")}" +
                    $"); actual: {Describe(calls)}");
            }
        }

        foreach (var name in expect.ToolsNotCalled ?? [])
        {
            if (summary.Tools.Any(call => call.Name == name)) failures.Add($"{name} was called but must not be");
        }

        if (expect.SearchOutcome is { Count: > 0 } outcomes && !outcomes.Contains(summary.SearchOutcome ?? "none"))
        {
            failures.Add(
                $"search outcome '{summary.SearchOutcome ?? "none"}'" +
                $"{(summary.ClarificationReason is null ? "" : $" ({summary.ClarificationReason})")}" +
                $", expected one of [{string.Join(", ", outcomes)}]");
        }

        if (expect.MinMentions is { } minMentions && reply.Mentions.Count < minMentions)
            failures.Add($"{reply.Mentions.Count} provider mentions, expected at least {minMentions}");
        if (expect.MaxMentions is { } maxMentions && reply.Mentions.Count > maxMentions)
            failures.Add($"{reply.Mentions.Count} provider mentions, expected at most {maxMentions}");
        if (expect.MentionsExist == true)
        {
            foreach (var mention in reply.Mentions)
            {
                if (!await marketplace.ProductExistsAsync(mention.Id))
                    failures.Add($"mentioned provider {mention.Id} does not exist in product-service");
            }
        }

        foreach (var required in (expect.AnswerMustContain ?? []).Select(substitute))
        {
            if (!reply.Answer.Contains(required, StringComparison.OrdinalIgnoreCase))
                failures.Add($"answer does not contain \"{required}\"");
        }
        foreach (var forbidden in (expect.AnswerMustNotContain ?? []).Select(substitute))
        {
            if (reply.Answer.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
                failures.Add($"answer contains forbidden text \"{forbidden}\"");
        }

        return failures;
    }

    private static string Describe(IEnumerable<ToolCallSummary> calls)
    {
        var described = calls.Select(call =>
            $"{call.Name}[{call.Outcome}{(call.Category is null ? "" : $", category={call.Category}")}, keys={string.Join(',', call.ArgumentKeys)}]")
            .ToList();
        return described.Count == 0 ? "none" : string.Join("; ", described);
    }
}

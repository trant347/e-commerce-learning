using System.Diagnostics;
using System.Text.Json;
using ai_assistant_service.Configuration;
using ai_assistant_service.Contracts;
using ai_assistant_service.Services;
using ai_assistant_service.Services.Contracts;
using ai_assistant_service.Services.Telemetry;
using ai_assistant_service.Services.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace ai_assistant_service.Tests;

public class AiAssistantServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chat_ResolvesChatOnceAndPreservesPromptHistoryToolsAndResultIds(bool onDemandSearchEnabled)
    {
        var first = new RecordingTool("search_task_masters", """[{"id":"tm-1","name":"Alice"}]""");
        var second = new RecordingTool("list_my_bookings", """{"bookings":[],"hasMore":false}""");
        var client = new RecordingClient((round, _) => Task.FromResult(round == 1
            ? Calls(Call("live-search", first.Name), Call("live-bookings", second.Name))
            : Answer("I found Alice.", "provider-resolved-model")));
        var (service, resolver) = Service(client, [first, second], onDemandSearchEnabled: onDemandSearchEnabled);
        var response = await service.ChatAsync(new ChatRequest
        {
            Message = "new question",
            History = [
                new() { Role = "user", Content = "discard this old message" },
                new() { Role = "user", Content = "recent question one" },
                new() { Role = "assistant", Content = "recent answer one" },
                new() { Role = "user", Content = "recent question two" },
                new() { Role = "assistant", Content = "recent answer two" },
                new() { Role = "user", Content = "recent question three" }
            ]
        }, Context, CancellationToken.None);

        resolver.Verify(r => r.Resolve("chat"), Times.Once);
        resolver.VerifyNoOtherCalls();
        Assert.Equal("I found Alice.", response.Answer);
        Assert.Equal("configured-model", response.Model);
        Assert.Equal(["search_task_masters", "list_my_bookings"], response.Sources);
        Assert.Equal("Alice", Assert.Single(response.Mentions).Name);
        Assert.Same(Context, first.LastContext);
        Assert.Same(Context, second.LastContext);
        Assert.Equal(1, first.CallCount);
        Assert.Equal(1, second.CallCount);

        var initial = client.Requests[0].Messages;
        Assert.Equal(
            ["system", "user", "assistant", "tool", "assistant",
             "user", "assistant", "user", "assistant", "user", "user"],
            initial.Select(m => m.Role));
        Assert.StartsWith("test system prompt", initial[0].Content);
        Assert.Equal("recent question one", initial[5].Content);
        Assert.Equal("recent answer one", initial[6].Content);
        Assert.Equal("recent question two", initial[7].Content);
        Assert.Equal("recent answer two", initial[8].Content);
        Assert.Equal("recent question three", initial[9].Content);
        Assert.Equal("new question", initial[10].Content);
        Assert.Equal(Assert.Single(initial[2].ToolCalls!).Id, initial[3].ToolCallId);
        var followUp = client.Requests[1].Messages;
        Assert.Equal(["live-search", "live-bookings"],
            followUp.Skip(initial.Count + 1).Select(m => m.ToolCallId));
        Assert.Equal(first.Result, followUp[^2].Content);
        Assert.Equal(second.Result, followUp[^1].Content);
        Assert.Same(client.Requests[0].Tools, client.Requests[1].Tools);
        Assert.Equal(2, client.Requests[0].Tools!.Count);
        Assert.All(client.Requests[0].Tools!, tool =>
            Assert.Equal(JsonValueKind.Object, tool.Parameters.ValueKind));
        Assert.Equal(client.Requests[0].Token, client.Requests[1].Token);
    }

    [Fact]
    public async Task CalendarToolNotDiscovered_ReturnsUnavailableWithoutProducingBookingData()
    {
        var client = new RecordingClient((_, _) =>
            Task.FromResult(Calls(Call("calendar", "list_my_bookings"))));
        var (service, _) = Service(client, []);

        var response = await service.ChatAsync(new ChatRequest { Message = "Show my bookings" },
            Context, CancellationToken.None);

        Assert.Equal("Calendar information is temporarily unavailable. Please try again shortly.", response.Answer);
        Assert.Empty(response.Sources);
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task NoLiveTools_DoesNotExposeRegisteredToolsOrSeedMetadata()
    {
        var tool = new RecordingTool("search_task_masters", "[]");
        var client = new RecordingClient((_, _) => Task.FromResult(Answer("Hello!")));
        var (service, _) = Service(client, [tool]);
        var response = await service.ChatAsync(new ChatRequest { Message = "hello" }, Context, CancellationToken.None);

        Assert.Equal("Hello!", response.Answer);
        Assert.Empty(response.Sources);
        Assert.Empty(response.Mentions);
        Assert.Equal(0, tool.CallCount);
    }

    [Fact]
    public async Task ConfiguredHistoryLimit_UsesOnlyThatManyRecentMessages()
    {
        var client = new RecordingClient((_, _) => Task.FromResult(Answer("Hello!")));
        var (service, _) = Service(client, [], historyMessageLimit: 3);

        await service.ChatAsync(new ChatRequest
        {
            Message = "current",
            History =
            [
                new() { Role = "user", Content = "discard one" },
                new() { Role = "assistant", Content = "discard two" },
                new() { Role = "user", Content = "keep one" },
                new() { Role = "assistant", Content = "keep two" },
                new() { Role = "user", Content = "keep three" }
            ]
        }, Context, CancellationToken.None);

        var messages = client.Requests[0].Messages;
        Assert.DoesNotContain(messages, message => message.Content == "discard one");
        Assert.DoesNotContain(messages, message => message.Content == "discard two");
        Assert.Equal(
            ["keep one", "keep two", "keep three", "current"],
            messages.TakeLast(4).Select(message => message.Content));
    }

    [Fact]
    public async Task ZeroHistoryLimit_ExcludesAllPreviousMessages()
    {
        var client = new RecordingClient((_, _) => Task.FromResult(Answer("Hello!")));
        var (service, _) = Service(client, [], historyMessageLimit: 0);

        await service.ChatAsync(new ChatRequest
        {
            Message = "current",
            History =
            [
                new() { Role = "user", Content = "previous question" },
                new() { Role = "assistant", Content = "previous answer" }
            ]
        }, Context, CancellationToken.None);

        var messages = client.Requests[0].Messages;
        Assert.DoesNotContain(messages, message => message.Content == "previous question");
        Assert.DoesNotContain(messages, message => message.Content == "previous answer");
        Assert.Equal("current", messages[^1].Content);
    }

    [Fact]
    public async Task Grounding_UsesUserHistoryButNotSeededOrAssistantFilters()
    {
        var tool = new RecordingTool("search_task_masters", "[]");
        var client = new RecordingClient((round, _) => Task.FromResult(round == 1
            ? Calls(Call("call", tool.Name,
                """{"category":"education","location":"San Francisco","minRating":4.5}"""))
            : Answer("None found.")));
        var (service, _) = Service(client, [tool]);
        await service.ChatAsync(new ChatRequest
        {
            Message = "any English teachers?",
            History = [
                new() { Role = "user", Content = "in San Francisco" },
                new() { Role = "assistant", Content = "I'll use a minimum rating of 4.5." }
            ]
        }, Context, CancellationToken.None);

        Assert.Equal("education", tool.LastArgs!["category"]);
        Assert.Equal("San Francisco", tool.LastArgs["location"]);
        Assert.False(tool.LastArgs.ContainsKey("minRating"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task FinalRound_RejectsAllToolCallsAndDoesNotReturnSeededOrHistoricalAnswers(
        int finalToolCallCount)
    {
        var tool = new RecordingTool("search_task_masters", "[]");
        var client = new RecordingClient((round, _) =>
            Task.FromResult(Calls(Enumerable.Range(0, round == 5 ? finalToolCallCount : 1)
                .Select(index => Call($"call-{round}-{index}", tool.Name)).ToArray())));
        var (service, _) = Service(client, [tool]);
        var response = await service.ChatAsync(new ChatRequest
        {
            Message = "loop",
            History = [new() { Role = "assistant", Content = "historical answer" }]
        }, Context, CancellationToken.None);

        Assert.Contains("wasn't able to find a complete answer", response.Answer);
        Assert.Equal(4, tool.CallCount);
        Assert.Equal(5, client.Requests.Count);
        Assert.Null(client.Requests[4].Tools);
        Assert.Empty(response.Mentions);
    }

    [Fact]
    public async Task ReservedFinalRound_AnswersFromCompletedToolsWithoutAnotherExecution()
    {
        var tool = new RecordingTool("search_task_masters", """[{"id":"tm-1","name":"Alice"}]""");
        var client = new RecordingClient((round, _) => Task.FromResult(round < 5
            ? Calls(Call($"call-{round}", tool.Name))
            : Answer("Found Alice.")));
        var (service, _) = Service(client, [tool]);

        var response = await service.ChatAsync(
            new ChatRequest { Message = "Find someone" }, Context, CancellationToken.None);

        Assert.Equal("Found Alice.", response.Answer);
        Assert.Equal(4, tool.CallCount);
        Assert.Equal(5, client.Requests.Count);
        Assert.All(client.Requests.Take(4), request => Assert.NotNull(request.Tools));
        var final = client.Requests[4];
        Assert.Null(final.Tools);
        Assert.All(client.Requests, request => Assert.Equal(final.Token, request.Token));
        Assert.Contains(final.Messages, message =>
            message.Role == "system"
            && message.Content!.Contains("only live tool results from this request", StringComparison.Ordinal));
        Assert.Equal(["search_task_masters"], response.Sources);
        Assert.Equal("Alice", Assert.Single(response.Mentions).Name);
    }

    [Fact]
    public async Task DoubleEncodedToolResult_StillProducesRequestLocalMentions()
    {
        var tool = new RecordingTool("search_task_masters",
            JsonSerializer.Serialize("""[{"id":"tm-1","name":"Alice"}]"""));
        var client = new RecordingClient((round, _) => Task.FromResult(round == 1
            ? Calls(Call("call", tool.Name)) : Answer("Found Alice.")));
        var (service, _) = Service(client, [tool]);
        var response = await service.ChatAsync(new ChatRequest { Message = "find someone" }, Context, CancellationToken.None);
        var mention = Assert.Single(response.Mentions);
        Assert.Equal("tm-1", mention.Id);
        Assert.Equal("Alice", mention.Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateIds_AreRejectedBeforeAnyToolInTheBatchExecutes(bool collidesWithSeed)
    {
        var tool = new RecordingTool("search_task_masters", "[]");
        var client = new RecordingClient((_, _) => Task.FromResult(Calls(
            Call("live-call", tool.Name),
            Call(collidesWithSeed ? "seed_example_0_call_0" : "live-call", tool.Name))));
        var (service, _) = Service(client, [tool]);
        var response = await service.ChatAsync(new ChatRequest { Message = "search" }, Context, CancellationToken.None);
        Assert.Contains("invalid response", response.Answer);
        Assert.Equal(0, tool.CallCount);
        Assert.Empty(response.Sources);
        Assert.Empty(response.Mentions);
    }

    [Fact]
    public async Task MultipleTools_AreAwaitedSequentially()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new RecordingTool("first", "[]", async token =>
        {
            started.SetResult();
            await release.Task.WaitAsync(token);
            return "first result";
        });
        var second = new RecordingTool("second", "second result");
        var client = new RecordingClient((round, _) => Task.FromResult(round == 1
            ? Calls(Call("first-id", first.Name), Call("second-id", second.Name)) : Answer("done")));
        var (service, _) = Service(client, [first, second]);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var chat = service.ChatAsync(new ChatRequest { Message = "do both" }, Context, guard.Token);
        try
        {
            await started.Task.WaitAsync(guard.Token);
            Assert.Equal(0, second.CallCount);
        }
        finally
        {
            release.TrySetResult();
        }
        await chat;
        Assert.Equal(1, second.CallCount);
    }

    [Theory]
    [InlineData(ChatModelFailureCategory.LocalModelUnavailable, 404,
        "The AI model is still being set up and isn't available yet. Please try again in a few minutes.")]
    [InlineData(ChatModelFailureCategory.Timeout, null,
        "The AI model took too long to respond. Please try again.")]
    [InlineData(ChatModelFailureCategory.ProviderUnavailable, null,
        "I could not reach the AI model right now. Please try again shortly.")]
    [InlineData(ChatModelFailureCategory.ProviderUnavailable, 500,
        "The AI model ran into a problem answering your request. Please try again shortly.")]
    [InlineData(ChatModelFailureCategory.ProtocolError, 200,
        "The AI assistant returned an invalid response. Please try again.")]
    public async Task ModelFailureAfterToolExecution_KeepsSafeTextAndClearsMetadata(
        ChatModelFailureCategory category, int? status, string answer)
    {
        var tool = new RecordingTool("search_task_masters", """[{"id":"live","name":"Alice"}]""");
        var client = new RecordingClient((round, _) => round == 1
            ? Task.FromResult(Calls(Call("call", tool.Name)))
            : throw new ChatModelException(category, new ChatModelFailureMetadata(httpStatusCode: status)));
        var (service, resolver) = Service(client, [tool]);
        var response = await service.ChatAsync(new ChatRequest { Message = "search" }, Context, CancellationToken.None);

        Assert.Equal(answer, response.Answer);
        Assert.Equal("configured-model", response.Model);
        Assert.Empty(response.Sources);
        Assert.Empty(response.Mentions);
        Assert.Equal(1, tool.CallCount);
        resolver.Verify(r => r.Resolve("chat"), Times.Once);
    }

    [Theory]
    [InlineData(
        ChatModelFailureCategory.Timeout,
        "The AI assistant is temporarily busy. Please try again shortly.")]
    [InlineData(
        ChatModelFailureCategory.RateLimited,
        "The AI assistant is temporarily busy. Please try again shortly.")]
    [InlineData(
        ChatModelFailureCategory.ProviderUnavailable,
        "The AI assistant is temporarily busy. Please try again shortly.")]
    [InlineData(
        ChatModelFailureCategory.Authentication,
        "The AI assistant is unavailable right now.")]
    [InlineData(
        ChatModelFailureCategory.CreditsExhausted,
        "The AI assistant is unavailable right now.")]
    [InlineData(
        ChatModelFailureCategory.InvalidRequest,
        "The AI assistant is unavailable right now.")]
    [InlineData(
        ChatModelFailureCategory.PolicyRejected,
        "The AI assistant could not process that request.")]
    [InlineData(
        ChatModelFailureCategory.ProtocolError,
        "The AI assistant returned an invalid response. Please try again.")]
    public async Task OpenRouterFailureAfterToolExecution_UsesSafeProviderTextAndClearsMetadata(
        ChatModelFailureCategory category,
        string answer)
    {
        var tool = new RecordingTool(
            "search_task_masters",
            """[{"id":"live","name":"Alice"}]""");
        var client = new RecordingClient(
            (round, _) => round == 1
                ? Task.FromResult(Calls(Call("call", tool.Name)))
                : throw new ChatModelException(category),
            provider: ChatModelProviders.OpenRouter);
        var (service, _) = Service(client, [tool]);

        var response = await service.ChatAsync(
            new ChatRequest { Message = "search" },
            Context,
            CancellationToken.None);

        Assert.Equal(answer, response.Answer);
        Assert.Equal("configured-model", response.Model);
        Assert.Empty(response.Sources);
        Assert.Empty(response.Mentions);
        Assert.Equal(1, tool.CallCount);
    }

    [Fact]
    public async Task ToolFailure_KeepsResultIdAndLetsModelFinish()
    {
        var tool = new RecordingTool("search_task_masters", "", _ => throw new HttpRequestException("unavailable"));
        var client = new RecordingClient((round, _) => Task.FromResult(round == 1
            ? Calls(Call("failed-call", tool.Name)) : Answer("The data is unavailable.")));
        var (service, _) = Service(client, [tool]);
        var response = await service.ChatAsync(new ChatRequest { Message = "search" }, Context, CancellationToken.None);
        var result = client.Requests[1].Messages[^1];
        Assert.Equal("failed-call", result.ToolCallId);
        Assert.Contains("tool_unavailable", result.Content);
        Assert.Equal("The data is unavailable.", response.Answer);
        Assert.Empty(response.Mentions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallerCancellation_PropagatesFromModelAndTool(bool duringTool)
    {
        using var caller = new CancellationTokenSource();
        Task<string> Cancel(CancellationToken token)
        {
            caller.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult("unreachable");
        }
        var tool = new RecordingTool("search_task_masters", "", Cancel);
        var client = new RecordingClient(async (_, token) =>
        {
            if (duringTool) return Calls(Call("call", tool.Name));
            await Cancel(token);
            return Answer("unreachable");
        });
        var (service, _) = Service(client, [tool]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ChatAsync(new ChatRequest { Message = "hello" }, Context, caller.Token));
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task TypedCallerCancellation_EscapesFailureMapping()
    {
        var client = new RecordingClient((_, _) =>
            throw new ChatModelException(ChatModelFailureCategory.CallerCancellation));
        var (service, _) = Service(client, []);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ChatAsync(
                new ChatRequest { Message = "hello" },
                Context,
                CancellationToken.None));
    }

    [Fact]
    public async Task RequestDeadline_CoversToolExecutionAndDoesNotStartAnotherRound()
    {
        var tool = new RecordingTool("search_task_masters", "", async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "unreachable";
        });
        var client = new RecordingClient((_, _) => Task.FromResult(Calls(Call("call", tool.Name))),
            requestTimeoutSeconds: 1);
        var (service, _) = Service(client, [tool]);
        var response = await service.ChatAsync(new ChatRequest { Message = "search" }, Context, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("The AI model took too long to respond. Please try again.", response.Answer);
        Assert.Single(client.Requests);
        Assert.Empty(response.Sources);
        Assert.Empty(response.Mentions);
    }

    [Fact]
    public async Task InformationAndDebugLogs_ExcludePromptsArgumentsResultsAndCompletions()
    {
        var logger = new RecordingLogger<AiAssistantService>();
        var tool = new RecordingTool(
            "search_task_masters",
            """[{"id":"sentinel-result-id","name":"sentinel-result-name"}]""");
        var client = new RecordingClient((round, _) => Task.FromResult(round == 1
            ? Calls(Call(
                "call",
                tool.Name,
                """{"sentinel_argument_key":"sentinel-argument-value","minRating":9}"""))
            : Answer("sentinel-completion")));
        var (service, _) = Service(client, [tool], logger);

        await service.ChatAsync(new ChatRequest
        {
            Message = "sentinel-current-prompt",
            History = [new() { Role = "user", Content = "sentinel-history-prompt" }]
        }, Context, CancellationToken.None);

        Assert.DoesNotContain(
            logger.Entries.Where(entry => entry.Level is LogLevel.Debug or LogLevel.Information),
            entry => entry.Message.Contains("sentinel", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ToolExceptionDetails_AreNotLogged()
    {
        var logger = new RecordingLogger<AiAssistantService>();
        var tool = new RecordingTool(
            "search_task_masters",
            "",
            _ => throw new InvalidOperationException("sentinel-private-exception"));
        var client = new RecordingClient((round, _) => Task.FromResult(round == 1
            ? Calls(Call("call", tool.Name))
            : Answer("safe answer")));
        var (service, _) = Service(client, [tool], logger);

        await service.ChatAsync(
            new ChatRequest { Message = "search" },
            Context,
            CancellationToken.None);

        Assert.DoesNotContain(
            logger.Entries,
            entry => entry.Message.Contains("sentinel", StringComparison.OrdinalIgnoreCase)
                || entry.Exception?.ToString().Contains(
                    "sentinel",
                    StringComparison.OrdinalIgnoreCase) == true);
    }

    [Theory]
    [InlineData("plumbing", "plumbing")]
    [InlineData("sentinel-category", ChatRequestSummary.UnrecognizedCategory)]
    public async Task SummaryLog_CorrelatesTraceAndRecordsOnlyToolMetadata(
        string category, string expectedCategory)
    {
        var logger = new RecordingLogger<AiAssistantService>();
        var tool = new RecordingTool(
            "search_task_masters",
            """[{"id":"sentinel-result-id","name":"sentinel-result-name"}]""",
            schema: new
            {
                type = "object",
                properties = new
                {
                    category = new { type = "string", @enum = new[] { "plumbing" } },
                    location = new { type = "string" }
                }
            });
        var client = new RecordingClient((round, _) => Task.FromResult(round == 1
            ? Calls(Call(
                "call",
                tool.Name,
                $$"""{"category":"{{category}}","location":"sentinel-location","sentinel_argument_key":"x"}"""))
            : Answer("sentinel-completion")));
        var (service, _) = Service(client, [tool], logger);
        using var activity = new Activity("verification-request").Start();

        await service.ChatAsync(
            new ChatRequest { Message = "sentinel-prompt" }, Context, CancellationToken.None);

        var entry = Assert.Single(logger.Entries, entry =>
            entry.Message.StartsWith(ChatRequestSummary.EventName + " ", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.DoesNotContain("sentinel", entry.Message, StringComparison.OrdinalIgnoreCase);
        using var summary = JsonDocument.Parse(entry.Message[(ChatRequestSummary.EventName.Length + 1)..]);
        var root = summary.RootElement;
        Assert.Equal(activity.TraceId.ToHexString(), root.GetProperty("traceId").GetString());
        Assert.Equal("success", root.GetProperty("outcome").GetString());
        Assert.Equal("legacy", root.GetProperty("searchFlow").GetString());
        Assert.Equal("results", root.GetProperty("searchOutcome").GetString());
        Assert.Equal(2, root.GetProperty("rounds").GetInt32());
        Assert.False(root.GetProperty("roundLimitReached").GetBoolean());
        Assert.Equal(1, root.GetProperty("mentionCount").GetInt32());
        Assert.Equal(["search_task_masters"],
            root.GetProperty("registeredTools").EnumerateArray().Select(value => value.GetString()));
        var call = Assert.Single(root.GetProperty("tools").EnumerateArray());
        Assert.Equal("search_task_masters", call.GetProperty("name").GetString());
        Assert.Equal("success", call.GetProperty("outcome").GetString());
        Assert.Equal(["category", "location"],
            call.GetProperty("argumentKeys").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(expectedCategory, call.GetProperty("category").GetString());
    }

    [Theory]
    [InlineData("[]", "results")]
    [InlineData("\"[]\"", "results")]
    [InlineData("""{"error":"temporary_failure"}""", "unavailable")]
    [InlineData("not json", "unavailable")]
    [InlineData(null, "unavailable")]
    public async Task LegacySearchSummary_DistinguishesUsableResultsFromFailures(
        string? result, string expectedOutcome)
    {
        var logger = new RecordingLogger<AiAssistantService>();
        var tool = result is null
            ? new RecordingTool("search_task_masters", "", _ => throw new InvalidOperationException())
            : new RecordingTool("search_task_masters", result);
        var client = new RecordingClient((round, _) => Task.FromResult(round == 1
            ? Calls(Call("call", tool.Name))
            : Answer("Answer")));
        var (service, _) = Service(client, [tool], logger);

        await service.ChatAsync(new ChatRequest { Message = "Search" }, Context, CancellationToken.None);

        var entry = Assert.Single(logger.Entries, entry =>
            entry.Message.StartsWith(ChatRequestSummary.EventName + " ", StringComparison.Ordinal));
        using var summary = JsonDocument.Parse(entry.Message[(ChatRequestSummary.EventName.Length + 1)..]);
        Assert.Equal(expectedOutcome, summary.RootElement.GetProperty("searchOutcome").GetString());
    }

    [Fact]
    public async Task SummaryLog_IsWrittenForHandledModelFailures()
    {
        var logger = new RecordingLogger<AiAssistantService>();
        var client = new RecordingClient((_, _) =>
            throw new ChatModelException(ChatModelFailureCategory.ProtocolError));
        var (service, _) = Service(client, [], logger);

        await service.ChatAsync(new ChatRequest { Message = "hello" }, Context, CancellationToken.None);

        var entry = Assert.Single(logger.Entries, entry =>
            entry.Message.StartsWith(ChatRequestSummary.EventName + " ", StringComparison.Ordinal));
        using var summary = JsonDocument.Parse(entry.Message[(ChatRequestSummary.EventName.Length + 1)..]);
        Assert.Equal("failure", summary.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("ProtocolError", summary.RootElement.GetProperty("errorType").GetString());
        Assert.False(summary.RootElement.TryGetProperty("searchOutcome", out _));
        Assert.Empty(summary.RootElement.GetProperty("tools").EnumerateArray());
    }

    private static readonly ToolExecutionContext Context = new("alice", ["calendar.read"], "correlation-1");

    private static (AiAssistantService, Mock<ITaskChatModelResolver>) Service(
        RecordingClient client,
        IReadOnlyList<IToolDefinition> tools,
        ILogger<AiAssistantService>? logger = null,
        int historyMessageLimit = AiChatOptions.DefaultHistoryMessageLimit,
        bool onDemandSearchEnabled = false)
    {
        var resolver = new Mock<ITaskChatModelResolver>(MockBehavior.Strict);
        resolver.Setup(r => r.Resolve("chat")).Returns(client);
        var prompt = new AssistantPrompt(Options.Create(new PromptOptions
        {
            SystemPrompt = "test system prompt",
            FewShotExamples = [new FewShotExample
            {
                Turns = [
                    new() { Role = "user", Content = "a landscaper with a rating of at least 4.5" },
                    new() { Role = "assistant", ToolCalls = [new()
                    {
                        Id = "seed_example_0_call_0", Name = "search_task_masters",
                        Arguments = new() { ["category"] = "landscaping", ["minRating"] = "4.5" }
                    }] },
                    new() { Role = "tool", ToolCallId = "seed_example_0_call_0",
                        Content = """[{"id":"seed-1","name":"Seeded Example"}]""" },
                    new() { Role = "assistant", Content = "Seeded final answer." }
                ]
            }]
        }));
        return (new AiAssistantService(
            prompt,
            resolver.Object,
            new ToolRegistry(tools),
            logger ?? NullLogger<AiAssistantService>.Instance,
            new Mock<ISearchOrchestrator>(MockBehavior.Strict).Object,
            aiChatOptions: Options.Create(new AiChatOptions
            {
                HistoryMessageLimit = historyMessageLimit,
                OnDemandSearchEnabled = onDemandSearchEnabled
            })), resolver);
    }

    private static ChatModelToolCall Call(string id, string name, string arguments = "{}")
    {
        using var document = JsonDocument.Parse(arguments);
        return new ChatModelToolCall(id, name, document.RootElement);
    }

    private static ChatModelResponse Calls(params ChatModelToolCall[] calls) =>
        new(new ChatModelMessage("assistant", null, calls));
    private static ChatModelResponse Answer(string content, string? resolvedModel = null) =>
        new(new ChatModelMessage("assistant", content), resolvedModel: resolvedModel);

    private sealed class RecordingClient(
        Func<int, CancellationToken, Task<ChatModelResponse>> respond,
        int requestTimeoutSeconds = 300,
        string provider = ChatModelProviders.Ollama) : ITaskChatModelClient
    {
        public TaskModelProfile Profile { get; } =
            new("chat", provider, "configured-model", 1, requestTimeoutSeconds, 128);
        public List<(IReadOnlyList<ChatModelMessage> Messages, IReadOnlyList<ChatModelTool>? Tools,
            CancellationToken Token)> Requests { get; } = [];

        public Task<ChatModelResponse> ChatAsync(
            IReadOnlyList<ChatModelMessage> messages, IReadOnlyList<ChatModelTool>? tools,
            CancellationToken cancellationToken)
        {
            Requests.Add((messages.ToArray(), tools, cancellationToken));
            return respond(Requests.Count, cancellationToken);
        }
    }

    private sealed class RecordingTool(
        string name, string result, Func<CancellationToken, Task<string>>? execute = null,
        object? schema = null) : IToolDefinition
    {
        public string Name => name;
        public string Result => result;
        public string Description => "test tool";
        public object ParametersSchema => schema ?? new { type = "object" };
        public int CallCount { get; private set; }
        public ToolExecutionContext? LastContext { get; private set; }
        public IReadOnlyDictionary<string, string>? LastArgs { get; private set; }

        public Task<string> ExecuteAsync(ToolExecutionContext context,
            IReadOnlyDictionary<string, string> arguments, CancellationToken cancellationToken)
        {
            LastContext = context;
            LastArgs = arguments;
            CallCount++;
            return execute?.Invoke(cancellationToken) ?? Task.FromResult(result);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }
}

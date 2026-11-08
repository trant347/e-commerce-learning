using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using ai_assistant_service.Configuration;
using ai_assistant_service.Contracts;
using ai_assistant_service.Services;
using ai_assistant_service.Services.ChatModels;
using ai_assistant_service.Services.Clients;
using ai_assistant_service.Services.Contracts;
using ai_assistant_service.Services.Tools;
using Xunit;
using Xunit.Abstractions;

namespace ai_assistant_service.Tests;

public partial class CategoryFirstIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public CategoryFirstIntegrationTests(ITestOutputHelper output) => _output = output;

    [LocalSearchComparisonFact]
    public async Task LiveLocalSearchComparison()
    {
        var reportPath = Environment.GetEnvironmentVariable("AI_SEARCH_COMPARISON_REPORT")
            ?? throw new InvalidOperationException("Set AI_SEARCH_COMPARISON_REPORT to an artifact path.");
        using var http = new HttpClient
        {
            BaseAddress = new Uri("http://localhost:11434"),
            Timeout = Timeout.InfiniteTimeSpan
        };
        using var warmupTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        using var warmup = await http.PostAsJsonAsync("/api/generate",
            new { model = "qwen3:8b", keep_alive = "30m" }, warmupTimeout.Token);
        warmup.EnsureSuccessStatusCode();
        var samples = new List<ComparisonSample>();
        var cases = new[]
        {
            (Id: "provider_search_unfiltered", Message: "Find a carpenter", Search: true),
            (Id: "provider_search", Message: "Find a carpenter in Chicago, IL under $50/hour", Search: true),
            (Id: "greeting", Message: "Hello", Search: false),
            (Id: "bookings", Message: "Show my bookings", Search: false)
        };
        for (var repetition = 0; repetition < 5; repetition++)
        {
            foreach (var scenario in cases)
            {
                // Alternate order so one flow does not always inherit a warmed prompt cache.
                foreach (var enabled in repetition % 2 == 0 ? new[] { false, true } : new[] { true, false })
                {
                    var adapter = new UsageRecordingClient(new OllamaChatModelClient(http));
                    var client = new TaskChatModelClient(
                        new TaskModelProfile("chat", ChatModelProviders.Ollama, "qwen3:8b", 600, 3000, 1024),
                        adapter);
                    var search = new ComparisonTool("search_task_masters");
                    var bookings = new ComparisonTool("get_bookings");
                    var unusedModel = new RecordingChat(_ => throw new InvalidOperationException());
                    var jev = new RecordingJev(_ => throw new InvalidOperationException("No paid Jev calls"));
                    OutcomeRecordingSearch? searchOutcomes = null;
                    var service = Service(unusedModel, jev, new RecordingTool("search_task_masters", "[]"),
                        bookings, semanticProvider: "ChatModel", chatOverride: client,
                        configureRegistry: registry => registry.Register(search),
                        onDemandSearchEnabled: enabled,
                        decorateSearch: inner => searchOutcomes = new OutcomeRecordingSearch(inner));
                    var elapsed = Stopwatch.StartNew();
                    var response = await service.ChatAsync(new ChatRequest { Message = scenario.Message },
                        Context, CancellationToken.None);
                    var completed = scenario.Search
                        ? search.Calls == 1 && response.Sources.Contains("search_task_masters")
                          && search.Arguments?.GetValueOrDefault("category") == "carpentry"
                          && (scenario.Id == "provider_search_unfiltered"
                              || (search.Arguments?.GetValueOrDefault("location") == "Chicago, IL"
                                  && search.Arguments?.GetValueOrDefault("maxRate") == "50"))
                        : search.Calls == 0 && (scenario.Id != "bookings" || bookings.Calls == 1);
                    samples.Add(new ComparisonSample(scenario.Id, enabled ? "on_demand" : "eager",
                        repetition + 1, elapsed.Elapsed.TotalSeconds, adapter.Rounds, adapter.InputTokens,
                        adapter.OutputTokens, adapter.UsageReportedRounds, adapter.Failures,
                        search.Calls, bookings.Calls, completed, searchOutcomes!.Outcomes.ToArray(),
                        searchOutcomes.BudgetExhausted, adapter.FinalAnswerRoundUsed));
                    await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new
                    {
                        measuredAtUtc = DateTimeOffset.UtcNow,
                        model = "qwen3:8b",
                        provider = "Ollama",
                        categoryProvider = "ChatModel",
                        roundTimeoutSeconds = 600,
                        requestTimeoutSeconds = 3000,
                        maxOutputTokens = 1024,
                        maxRequestRounds = 10,
                        scope = "Live local model; fixed single-category catalog and empty search/booking fixtures; not full-stack or Jev evaluation.",
                        samples
                    }, new JsonSerializerOptions { WriteIndented = true }));
                    _output.WriteLine(JsonSerializer.Serialize(samples[^1]));
                }
            }
        }
        Assert.Equal(40, samples.Count);
        // Failures are measurements, not grounds to discard a sample or approve rollout.
    }

    private sealed record ComparisonSample(
        string Scenario, string Flow, int Repetition, double Seconds, int Rounds,
        long InputTokens, long OutputTokens, int UsageReportedRounds, int Failures,
        int SearchCalls, int BookingCalls, bool ExpectedWorkCompleted,
        string[] SearchOutcomes, bool SearchBudgetExhausted, bool FinalAnswerRoundUsed);

    private sealed class OutcomeRecordingSearch(ISearchOrchestrator inner) : ISearchOrchestrator
    {
        public List<string> Outcomes { get; } = [];
        public bool BudgetExhausted { get; private set; }

        public async Task<SearchResult> RunAsync(SearchRequestContext context,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var result = await inner.RunAsync(context, cancellationToken);
                Outcomes.Add(result switch
                {
                    SearchResult.Results => "results",
                    SearchResult.NeedsClarification { Reason: SearchClarificationReason.Filters } => "filter_clarification",
                    SearchResult.NeedsClarification => "category_clarification",
                    SearchResult.NoMatch => "no_match",
                    SearchResult.NotApplicable => "not_applicable",
                    SearchResult.Unavailable => "unavailable",
                    _ => throw new InvalidOperationException("Unknown search outcome")
                });
                return result;
            }
            catch (RoundBudgetExceededException)
            {
                BudgetExhausted = true;
                throw;
            }
        }
    }

    private sealed class UsageRecordingClient(IChatModelClient inner) : IChatModelClient
    {
        public int Rounds { get; private set; }
        public long InputTokens { get; private set; }
        public long OutputTokens { get; private set; }
        public int UsageReportedRounds { get; private set; }
        public int Failures { get; private set; }
        public bool FinalAnswerRoundUsed { get; private set; }

        public async Task<ChatModelResponse> ChatAsync(ChatModelRequest request, CancellationToken token)
        {
            Rounds++;
            FinalAnswerRoundUsed |= request.Messages.Any(message =>
                message.Role == ChatModelRoles.System
                && message.Content?.StartsWith("This is the final answer round.", StringComparison.Ordinal) == true);
            try
            {
                var response = await inner.ChatAsync(request, token);
                if (response.Usage is { InputTokens: not null, OutputTokens: not null } usage)
                {
                    UsageReportedRounds++;
                    InputTokens += usage.InputTokens.Value;
                    OutputTokens += usage.OutputTokens.Value;
                }
                return response;
            }
            catch
            {
                Failures++;
                throw;
            }
        }
    }

    private sealed class ComparisonTool(string name) : IToolDefinition
    {
        public string Name => name;
        public string Description => name == "search_task_masters"
            ? "Search marketplace providers. Results do not verify availability."
            : "Get the current user's bookings.";
        public object ParametersSchema => name == "search_task_masters"
            ? JsonSerializer.Deserialize<JsonElement>("""
                {"type":"object","properties":{"category":{"type":"string","enum":["carpentry"]},
                 "location":{"type":"string"},"minRate":{"type":"number"},"maxRate":{"type":"number"},
                 "minRating":{"type":"number"}}}
                """)
            : JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{}}""");
        public int Calls { get; private set; }
        public IReadOnlyDictionary<string, string>? Arguments { get; private set; }

        public Task<string> ExecuteAsync(ToolExecutionContext context,
            IReadOnlyDictionary<string, string> arguments, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            Arguments = new Dictionary<string, string>(arguments);
            return Task.FromResult("[]");
        }
    }
}

public sealed class LocalSearchComparisonFactAttribute : FactAttribute
{
    public LocalSearchComparisonFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AI_SEARCH_COMPARISON_LIVE") != "1")
            Skip = "Opt-in local Ollama comparison; never runs network calls in the default suite.";
    }
}

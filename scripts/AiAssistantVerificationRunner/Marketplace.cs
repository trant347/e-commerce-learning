using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace AiAssistantVerification;

sealed record ServiceUrls(string Ai, string Auth, string Product, string Calendar);

sealed class Marketplace(ServiceUrls urls) : IDisposable
{
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Dictionary<string, bool> _productExists = new(StringComparer.Ordinal);

    public ServiceUrls Urls => urls;

    /// <summary>Bearer token for authenticated product reads such as <c>GET /products/{id}</c>.</summary>
    public string? ReadToken { get; set; }

    public async Task<(bool Ready, string Detail)> WaitReadyAsync(
        string label, string url, Func<HttpStatusCode, bool> isReady, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var last = "no response";
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var response = await _http.GetAsync(url, cts.Token);
                if (isReady(response.StatusCode)) return (true, $"{label} ready ({(int)response.StatusCode})");
                last = $"HTTP {(int)response.StatusCode}";
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                last = exception.GetType().Name;
            }
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
        return (false, $"{label} not ready at {url} after {timeout.TotalSeconds:0}s: {last}");
    }

    public static string NewPassword() =>
        "Av1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();

    public async Task RegisterAsync(string username, string password)
    {
        using var response = await _http.PostAsJsonAsync($"{urls.Auth}/register", new
        {
            username,
            password,
            email = $"{username}@example.com",
            firstName = "AI",
            lastName = "Verifier",
            role = "user"
        });
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Registering {username} returned HTTP {(int)response.StatusCode}.");
    }

    public async Task<string> AuthenticateAsync(string username, string password)
    {
        using var response = await _http.PostAsJsonAsync($"{urls.Auth}/authenticate", new { username, password });
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Authenticating {username} returned HTTP {(int)response.StatusCode}.");
        var token = (await response.Content.ReadAsStringAsync()).Trim().Trim('"');
        if (token.Count(character => character == '.') != 2)
            throw new InvalidOperationException($"Authenticating {username} did not return a JWT.");
        return token;
    }

    public async Task<bool> DeleteUserAsync(string adminToken, string username)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"{urls.Auth}/{Uri.EscapeDataString(username)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var response = await _http.SendAsync(request);
        return response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound or HttpStatusCode.OK;
    }

    /// <summary>Finds a previous run's fixture so repeated runs do not grow the shared catalog.</summary>
    public async Task<string?> FindTaskMasterAsync(SeedSpec seed)
    {
        using var response = await _http.GetAsync($"{urls.Product}/products?name={Uri.EscapeDataString(seed.Name)}");
        if (!response.IsSuccessStatusCode) return null;
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (body.RootElement.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in body.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("name", out var name) && name.GetString() == seed.Name
                && item.TryGetProperty("location", out var location) && location.GetString() == seed.Location
                && item.TryGetProperty("jobCategories", out var categories)
                && categories.ValueKind == JsonValueKind.Array
                && seed.JobCategories.All(category =>
                    categories.EnumerateArray().Any(value => value.GetString() == category))
                && item.TryGetProperty("id", out var id))
            {
                return id.GetString();
            }
        }
        return null;
    }

    /// <summary>Creates a TaskMaster through the real application + admin acceptance APIs.</summary>
    public async Task<string> CreateTaskMasterAsync(SeedSpec seed, string applicantToken, string adminToken)
    {
        using var submit = new HttpRequestMessage(HttpMethod.Post, $"{urls.Product}/products/applications")
        {
            Content = JsonContent.Create(new
            {
                name = seed.Name,
                age = seed.Age,
                location = seed.Location,
                description = seed.Description,
                hourlyRateUsd = seed.HourlyRateUsd,
                jobCategories = seed.JobCategories
            })
        };
        submit.Headers.Authorization = new AuthenticationHeaderValue("Bearer", applicantToken);
        using var submitted = await _http.SendAsync(submit);
        if (!submitted.IsSuccessStatusCode)
            throw new InvalidOperationException($"Submitting the {seed.Key} application returned HTTP {(int)submitted.StatusCode}.");
        using var application = JsonDocument.Parse(await submitted.Content.ReadAsStringAsync());
        var applicationId = application.RootElement.GetProperty("id").GetString();

        using var accept = new HttpRequestMessage(HttpMethod.Put, $"{urls.Product}/products/applications/{applicationId}/accept");
        accept.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var accepted = await _http.SendAsync(accept);
        if (!accepted.IsSuccessStatusCode)
            throw new InvalidOperationException($"Accepting the {seed.Key} application returned HTTP {(int)accepted.StatusCode}.");
        using var acceptedBody = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
        var taskMasterId = acceptedBody.RootElement.GetProperty("createdTaskMasterId").GetString()
            ?? throw new InvalidOperationException("Accepted application did not return a TaskMaster ID.");

        if (!await ProductExistsAsync(taskMasterId))
            throw new InvalidOperationException($"Seeded TaskMaster {seed.Key} is not readable from product-service.");
        return taskMasterId;
    }

    public async Task<bool> ProductExistsAsync(string id)
    {
        if (_productExists.TryGetValue(id, out var known)) return known;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{urls.Product}/products/{Uri.EscapeDataString(id)}");
        if (ReadToken is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ReadToken);
        using var response = await _http.SendAsync(request);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException($"product-service rejected the existence check for {id} (HTTP {(int)response.StatusCode}).");
        return _productExists[id] = response.StatusCode == HttpStatusCode.OK;
    }

    public async Task<(int Status, long LatencyMs, ChatReply? Reply)> ChatAsync(
        string? token,
        string traceId,
        string message,
        IReadOnlyList<HistoryMessage>? history,
        TimeSpan timeout)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{urls.Ai}/api/ai-assistant/chat")
        {
            Content = JsonContent.Create(new { message, history })
        };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        // A fresh W3C trace per request lets the harness find this request's ai.chat.summary log.
        request.Headers.TryAddWithoutValidation(
            "traceparent", $"00-{traceId}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant()}-01");

        var stopwatch = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            using var response = await _http.SendAsync(request, cts.Token);
            var body = await response.Content.ReadAsStringAsync(cts.Token);
            stopwatch.Stop();
            ChatReply? reply = null;
            if (response.IsSuccessStatusCode)
            {
                try { reply = JsonSerializer.Deserialize<ChatReply>(body, Json.Lenient); }
                catch (JsonException) { reply = null; }
            }
            return ((int)response.StatusCode, stopwatch.ElapsedMilliseconds, reply);
        }
        catch (TaskCanceledException)
        {
            return (0, stopwatch.ElapsedMilliseconds, null);
        }
    }

    public void Dispose() => _http.Dispose();
}

sealed class SpendTracker : IDisposable
{
    private readonly HttpClient? _http;
    private readonly double _capUsd;
    private double? _startUsage;
    private double? _lastUsage;

    public SpendTracker(string? apiKey, double capUsd)
    {
        _capUsd = capUsd;
        if (string.IsNullOrWhiteSpace(apiKey)) return;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    public bool Tracked => _http is not null;

    public async Task StartAsync() => _startUsage = _lastUsage = await UsageAsync();

    /// <summary>Returns a blocking reason when another request could exceed the per-run cap.</summary>
    public async Task<string?> CheckAsync()
    {
        if (_http is null) return null;
        try
        {
            _lastUsage = await UsageAsync();
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
                                              or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return $"OpenRouter usage could not be read ({exception.GetType().Name}); stopping to stay under the spend cap.";
        }
        var spent = _lastUsage - _startUsage;
        return spent >= _capUsd
            ? $"OpenRouter spend for this run reached ${spent:0.0000} (cap ${_capUsd:0.00})."
            : null;
    }

    public SpendReport Report(string? note) => new(
        Tracked,
        _capUsd,
        _startUsage,
        _lastUsage,
        _startUsage is null || _lastUsage is null ? null : Math.Round(_lastUsage.Value - _startUsage.Value, 6),
        note);

    private async Task<double> UsageAsync()
    {
        for (var attempt = 1; ; attempt++)
        {
            using var response = await _http!.GetAsync("https://openrouter.ai/api/v1/key");
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 4)
            {
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt));
                continue;
            }
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return body.RootElement.GetProperty("data").GetProperty("usage").GetDouble();
        }
    }

    public void Dispose() => _http?.Dispose();
}

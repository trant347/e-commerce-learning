using System.Net;
using System.Text.Json;

namespace calendar_service.Services.Clients
{
    public interface ITaskMasterApiClient
    {
        Task<TaskMasterLookup?> GetByIdAsync(string id, string? bearerToken, CancellationToken ct);
        Task<TaskMasterLookup?> GetForNegotiationAsync(string id, string? bearerToken, CancellationToken ct);
    }

    public class TaskMasterLookup
    {
        public string Id { get; set; } = string.Empty;
        public string? Name { get; set; }
        public string? OwnerUsername { get; set; }
    }

    public class TaskMasterApiClient : ITaskMasterApiClient
    {
        private static readonly JsonSerializerOptions LookupJson = new() { PropertyNameCaseInsensitive = true };
        private readonly HttpClient _http;
        private readonly ILogger<TaskMasterApiClient> _logger;

        public TaskMasterApiClient(HttpClient http, ILogger<TaskMasterApiClient> logger)
        {
            _http = http;
            _logger = logger;
        }

        public async Task<TaskMasterLookup?> GetByIdAsync(string id, string? bearerToken, CancellationToken ct)
        {
            try
            {
                using var req = CreateRequest(id, bearerToken);
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogWarning("TaskMaster lookup {Id} returned {Status}", id, resp.StatusCode);
                    return null;
                }
                var json = await resp.Content.ReadAsStringAsync(ct);
                return JsonSerializer.Deserialize<TaskMasterLookup>(json, LookupJson);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to fetch TaskMaster {Id} from product-service", id);
                return null;
            }
        }

        public async Task<TaskMasterLookup?> GetForNegotiationAsync(string id, string? bearerToken, CancellationToken ct)
        {
            try
            {
                using var req = CreateRequest(id, bearerToken);
                using var response = await _http.SendAsync(req, ct);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    return null;
                if (!response.IsSuccessStatusCode)
                    throw new TaskMasterDependencyException(
                        response.StatusCode is HttpStatusCode.ServiceUnavailable
                            or HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout);

                await using var body = await response.Content.ReadAsStreamAsync(ct);
                var lookup = await JsonSerializer.DeserializeAsync<TaskMasterLookup>(body, LookupJson, ct);
                return lookup is not null && !string.IsNullOrWhiteSpace(lookup.Id)
                    ? lookup
                    : throw new TaskMasterDependencyException(isUnavailable: false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new TaskMasterDependencyException(isUnavailable: true, ex);
            }
            catch (JsonException ex)
            {
                throw new TaskMasterDependencyException(isUnavailable: false, ex);
            }
        }

        private static HttpRequestMessage CreateRequest(string id, string? bearerToken)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"/products/{Uri.EscapeDataString(id)}");
            if (!string.IsNullOrEmpty(bearerToken))
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearerToken);
            return request;
        }
    }

    internal sealed class TaskMasterDependencyException(bool isUnavailable, Exception? inner = null)
        : Exception("The TaskMaster lookup failed.", inner)
    {
        public bool IsUnavailable { get; } = isUnavailable;
    }
}

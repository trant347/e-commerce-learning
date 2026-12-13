using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiAssistantVerification;

static class IsolatedTarget
{
    private static readonly (string Service, string Port)[] Endpoints =
    [
        ("ai-assistant-service", "8080/tcp"),
        ("authentication-service", "8081/tcp"),
        ("product-service", "8080/tcp"),
        ("calendar-service", "8080/tcp")
    ];

    // Docker assigns the verification stack its ports; never permit known dev ports.
    private static readonly HashSet<int> DevPorts =
        [3000, 5432, 6379, 8000, 8001, 8080, 8081, 8082, 8084, 8085, 8086, 8400, 8500, 8600, 9092, 11434, 27017];

    public static async Task<ServiceUrls> ResolveAsync(
        string project, IReadOnlyDictionary<string, string> containers, string mongo)
    {
        if (!Regex.IsMatch(project, @"\Ataskmaster-ai-verify-[0-9a-f]{32}\z"))
            throw new BlockedException("Expected a disposable verification project from scripts/verify-ai-assistant.ps1.");
        if (containers.Count != Endpoints.Length ||
            Endpoints.Any(endpoint => !containers.ContainsKey(endpoint.Service)))
            throw new BlockedException("All four isolated service container IDs are required.");
        if (!Regex.IsMatch(mongo, @"\A[0-9a-f]{64}\z"))
            throw new BlockedException("A full Docker container ID is required for mongo.");

        await RequireLocalDockerAsync();
        var database = await InspectAsync(project, "mongo", mongo);
        var volumeName = $"{project}_mongo-data";
        if (!database.GetProperty("Mounts").EnumerateArray().Any(mount =>
                mount.GetProperty("Destination").GetString() == "/data/db" &&
                mount.GetProperty("Type").GetString() == "volume" &&
                mount.GetProperty("Name").GetString() == volumeName))
            throw new BlockedException("Mongo must use the verification project's own data volume.");
        var (volumeCode, volumeOutput) = await Docker.RunAsync(
            ["volume", "inspect", "--format", "{{json .Labels}}", volumeName],
            TimeSpan.FromSeconds(15), includeStderr: false);
        if (volumeCode != 0 || JsonSerializer.Deserialize<Dictionary<string, string>>(volumeOutput)
            ?.GetValueOrDefault("com.docker.compose.project") != project)
            throw new BlockedException("Mongo data volume is not owned by the verification project.");

        var urls = new List<string>();
        foreach (var (service, port) in Endpoints)
        {
            var container = await InspectAsync(project, service, containers[service]);
            var ports = container.GetProperty("NetworkSettings").GetProperty("Ports");
            if (!ports.TryGetProperty(port, out var bindings) ||
                bindings.ValueKind != JsonValueKind.Array || bindings.GetArrayLength() != 1 ||
                bindings[0].GetProperty("HostIp").GetString() != "127.0.0.1" ||
                !int.TryParse(bindings[0].GetProperty("HostPort").GetString(), out var hostPort) ||
                hostPort is < 1 or > 65535 || DevPorts.Contains(hostPort))
                throw new BlockedException($"{service} must have an isolated, non-dev loopback port.");
            urls.Add($"http://127.0.0.1:{hostPort}");
        }
        return new ServiceUrls(urls[0], urls[1], urls[2], urls[3]);
    }

    private static async Task RequireLocalDockerAsync()
    {
        var endpoint = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOCKER_CONTEXT"))
            ? Environment.GetEnvironmentVariable("DOCKER_HOST") : null;
        if (string.IsNullOrEmpty(endpoint))
        {
            var (code, output) = await Docker.RunAsync(
                ["context", "inspect", "--format", "{{.Endpoints.docker.Host}}"],
                TimeSpan.FromSeconds(15), includeStderr: false);
            if (code != 0)
                throw new BlockedException("Could not identify the verification Docker endpoint.");
            endpoint = output.Trim();
        }
        if (!endpoint.StartsWith("unix:///", StringComparison.Ordinal) &&
            !endpoint.StartsWith("npipe:////./pipe/", StringComparison.OrdinalIgnoreCase))
            throw new BlockedException("Verification requires a local Docker socket or named pipe.");
    }

    private static async Task<JsonElement> InspectAsync(string project, string service, string containerId)
    {
        if (!Regex.IsMatch(containerId, @"\A[0-9a-f]{64}\z"))
            throw new BlockedException($"A full Docker container ID is required for {service}.");
        var (code, output) = await Docker.RunAsync(
            ["container", "inspect", containerId], TimeSpan.FromSeconds(15), includeStderr: false);
        if (code != 0)
            throw new BlockedException($"Could not inspect the isolated {service} container.");
        using var document = JsonDocument.Parse(output);
        var container = document.RootElement[0];
        var labels = container.GetProperty("Config").GetProperty("Labels");
        var networks = container.GetProperty("NetworkSettings").GetProperty("Networks");
        if (labels.ValueKind != JsonValueKind.Object ||
            !labels.TryGetProperty("com.docker.compose.project", out var projectLabel) ||
            projectLabel.GetString() != project ||
            !labels.TryGetProperty("com.docker.compose.service", out var serviceLabel) ||
            serviceLabel.GetString() != service ||
            !container.GetProperty("State").GetProperty("Running").GetBoolean() ||
            networks.EnumerateObject().Count() != 1 ||
            !networks.TryGetProperty($"{project}_default", out _))
            throw new BlockedException($"{service} is not running on the isolated verification project network.");
        return container.Clone();
    }
}

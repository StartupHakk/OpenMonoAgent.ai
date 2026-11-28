using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenMono.Config;

namespace OpenMono.Panel;

public sealed class PanelModelView
{
    public required string Source { get; init; }
    public required string Endpoint { get; init; }
    public required string Model { get; init; }
    public bool ApiKeySet { get; init; }
    public string? ActiveProvider { get; init; }
}

public sealed class PanelModelUpdate
{
    public string? Source { get; init; }
    public string? Endpoint { get; init; }
    public string? Model { get; init; }
    public string? ApiKey { get; init; }
    public bool ApiKeySpecified { get; init; }
}

public sealed class PanelProjectView
{
    public string? Path { get; init; }
    public required string Mode { get; init; }
    public bool DockerAvailable { get; init; }
    public bool ConfirmRoot { get; init; }
}

public static class PanelModelService
{
    public const int DefaultInferencePort = 7474;

    public static PanelModelView Read(AppConfig config)
    {
        var active = ActiveProvider(config);
        var source = SourceOf(config, active);
        var keySet = source is "openai" or "anthropic" or "ollama"
            ? !string.IsNullOrEmpty(Provider(config, source).ApiKey)
            : !string.IsNullOrEmpty(config.Llm.ApiKey);
        return new PanelModelView
        {
            Source = source,
            Endpoint = config.Llm.Endpoint ?? "",
            Model = config.Llm.Model ?? "",
            ApiKeySet = keySet,
            ActiveProvider = active,
        };
    }

    public static PanelModelView Apply(AppConfig config, PanelModelUpdate update)
    {
        var source = (update.Source ?? Read(config).Source).Trim().ToLowerInvariant();
        if (source is not ("local" or "remote" or "openai" or "anthropic" or "ollama"))
            throw new PanelInputException(400, "invalid_body", "Source must be local, remote, openai, anthropic, or ollama.");

        if (source == "local")
        {
            config.Llm.Endpoint = "http://127.0.0.1:" + DefaultInferencePort.ToString(CultureInfo.InvariantCulture);
            ClearActive(config);
        }
        else if (source == "remote")
        {
            var endpoint = update.Endpoint ?? config.Llm.Endpoint;
            if (!IsHttpEndpoint(endpoint))
                throw new PanelInputException(400, "bad_endpoint", "Enter an address that starts with http:// or https://.");
            config.Llm.Endpoint = endpoint.Trim();
            ClearActive(config);
        }
        else
        {
            var provider = Provider(config, source);
            provider.Active = true;
            foreach (var (name, settings) in config.Providers)
            {
                if (!name.Equals(source, StringComparison.OrdinalIgnoreCase))
                    settings.Active = false;
            }
            if (update.Endpoint is not null)
            {
                if (!IsHttpEndpoint(update.Endpoint))
                    throw new PanelInputException(400, "bad_endpoint", "Enter an address that starts with http:// or https://.");
                provider.Endpoint = update.Endpoint.Trim();
                config.Llm.Endpoint = provider.Endpoint;
            }
            if (update.ApiKeySpecified)
                provider.ApiKey = update.ApiKey;
        }

        if (update.Model is not null)
            config.Llm.Model = update.Model;
        if (source is "local" or "remote" && update.ApiKeySpecified)
            config.Llm.ApiKey = update.ApiKey;

        WriteSettings(config, update, source);
        return Read(config);
    }

    public static bool IsHttpEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return false;
        return Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static void WriteSettings(AppConfig config, PanelModelUpdate update, string source)
    {
        var path = System.IO.Path.Combine(config.DataDirectory, "settings.json");
        Directory.CreateDirectory(config.DataDirectory);
        JsonObject root;
        if (File.Exists(path))
        {
            try
            {
                root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
            }
            catch (JsonException)
            {
                root = new JsonObject();
            }
        }
        else
        {
            root = new JsonObject();
        }

        var llm = root["llm"] as JsonObject ?? new JsonObject();
        root["llm"] = llm;
        llm["endpoint"] = config.Llm.Endpoint;
        llm["model"] = config.Llm.Model;
        if (source is "local" or "remote" && update.ApiKeySpecified)
            llm["api_key"] = update.ApiKey;

        if (config.Providers.Count > 0)
        {
            var providers = root["providers"] as JsonObject ?? new JsonObject();
            root["providers"] = providers;
            foreach (var (name, settings) in config.Providers)
            {
                var node = providers[name] as JsonObject ?? new JsonObject();
                providers[name] = node;
                node["active"] = settings.Active;
                if (source is "openai" or "anthropic" or "ollama")
                {
                    if (settings.Endpoint is not null)
                        node["endpoint"] = settings.Endpoint;
                    if (name.Equals(source, StringComparison.OrdinalIgnoreCase) && update.ApiKeySpecified)
                        node["api_key"] = update.ApiKey;
                    if (settings.Model is not null)
                        node["model"] = settings.Model;
                }
            }
        }

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
        PanelFiles.RestrictToUser(path);
    }

    private static string? ActiveProvider(AppConfig config)
    {
        foreach (var (name, settings) in config.Providers)
        {
            if (settings.Active)
                return name;
        }
        return null;
    }

    private static string SourceOf(AppConfig config, string? active)
    {
        if (active is not null && active.Equals("openai", StringComparison.OrdinalIgnoreCase)) return "openai";
        if (active is not null && active.Equals("anthropic", StringComparison.OrdinalIgnoreCase)) return "anthropic";
        if (active is not null && active.Equals("ollama", StringComparison.OrdinalIgnoreCase)) return "ollama";
        if (IsLoopback(config.Llm.Endpoint) || string.IsNullOrWhiteSpace(config.Llm.Endpoint))
            return "local";
        return "remote";
    }

    private static bool IsLoopback(string? endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            return false;
        return uri.Host is "127.0.0.1" or "localhost" or "::1";
    }

    private static ProviderSettings Provider(AppConfig config, string name)
    {
        foreach (var (key, settings) in config.Providers)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
                return settings;
        }
        var created = new ProviderSettings();
        config.Providers[name] = created;
        return created;
    }

    private static void ClearActive(AppConfig config)
    {
        foreach (var settings in config.Providers.Values)
            settings.Active = false;
    }
}

public static class PanelProjectService
{
    public static PanelProjectView Read(PanelState state, bool dockerAvailable) => new()
    {
        Path = state.ProjectPath,
        Mode = state.ProjectMode is "sandbox" or "folder" ? state.ProjectMode : "folder",
        DockerAvailable = dockerAvailable,
        ConfirmRoot = false,
    };

    public static PanelProjectView Apply(
        PanelState state,
        string? path,
        string? mode,
        bool confirmRoot,
        bool dockerAvailable,
        string homeDirectory)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathRooted(path))
            throw new PanelInputException(400, "path_not_absolute", "Enter a full path to a project folder.");

        var full = System.IO.Path.GetFullPath(path);
        if (!Directory.Exists(full))
            throw new PanelInputException(400, "not_a_folder", "That folder doesn't exist.");

        var chosen = string.IsNullOrWhiteSpace(mode) ? "folder" : mode.Trim().ToLowerInvariant();
        if (chosen is not ("sandbox" or "folder"))
            throw new PanelInputException(400, "invalid_body", "Mode must be sandbox or folder.");
        if (chosen == "sandbox" && !dockerAvailable)
            throw new PanelInputException(409, "docker_required", "Docker isn't running, so the box option isn't available.");

        if (!confirmRoot && IsBroad(full, homeDirectory))
            throw new PanelInputException(409, "broad_folder", "That folder is your whole home or disk. Choose a project folder.");

        state.ProjectPath = full;
        state.ProjectMode = chosen;
        return Read(state, dockerAvailable);
    }

    public static bool IsBroad(string full, string homeDirectory)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalized = TrimSlash(full);
        if (normalized.Length == 0)
            return true;
        var root = System.IO.Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(normalized, TrimSlash(root), cmp))
            return true;
        if (!string.IsNullOrWhiteSpace(homeDirectory))
        {
            var home = TrimSlash(System.IO.Path.GetFullPath(homeDirectory));
            if (string.Equals(normalized, home, cmp))
                return true;
        }
        return false;
    }

    private static string TrimSlash(string path)
        => path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
}

public sealed class PanelInputException : Exception
{
    public int Status { get; }
    public string Code { get; }

    public PanelInputException(int status, string code, string detail) : base(detail)
    {
        Status = status;
        Code = code;
    }
}

public sealed class PanelHealthService
{
    private readonly HttpMessageHandler? _handler;

    public PanelHealthService(HttpMessageHandler? handler = null) => _handler = handler;

    public async Task<PanelHealthReport> ProbeAsync(AppConfig config, bool accepting, CancellationToken ct)
    {
        var model = await ProbeModelAsync(config, ct).ConfigureAwait(false);
        return new PanelHealthReport
        {
            Agent = new AgentHealth { State = "up", Accepting = accepting },
            Model = model,
            InferenceProcess = new ProcessHealth { State = "absent" },
            Tunnel = new TunnelHealth { State = "absent" },
            Gpu = null,
            SettingsDrift = false,
            HostBridge = new HostBridgeHealth { State = "absent" },
        };
    }

    public async Task<PanelModelTest> TestAsync(AppConfig config, CancellationToken ct)
    {
        var probe = await ProbeModelAsync(config, ct).ConfigureAwait(false);
        var ok = probe.State == "up";
        return new PanelModelTest
        {
            Ok = ok,
            ModelId = ok ? probe.ModelId : null,
            Failure = ok ? null : probe.State is "unconfigured" ? "bad_endpoint" : probe.State,
        };
    }

    private async Task<ModelHealth> ProbeModelAsync(AppConfig config, CancellationToken ct)
    {
        var endpoint = config.Llm.Endpoint;
        if (!PanelModelService.IsHttpEndpoint(endpoint))
            return new ModelHealth { State = "unconfigured", Endpoint = endpoint };

        var url = endpoint.TrimEnd('/') + "/v1/models";
        try
        {
            using var client = _handler is null
                ? new HttpClient { Timeout = TimeSpan.FromSeconds(5) }
                : new HttpClient(_handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) };
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(config.Llm.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Llm.ApiKey);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var res = await client.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();
            if (res.StatusCode == HttpStatusCode.Unauthorized)
                return new ModelHealth { State = "auth", Endpoint = endpoint, LatencyMs = (int)sw.ElapsedMilliseconds };
            if (!res.IsSuccessStatusCode)
                return new ModelHealth { State = "down", Endpoint = endpoint, LatencyMs = (int)sw.ElapsedMilliseconds };
            var modelId = await ReadModelIdAsync(res, config.Llm.Model).ConfigureAwait(false);
            return new ModelHealth
            {
                State = "up",
                Endpoint = endpoint,
                ModelId = modelId,
                LatencyMs = (int)sw.ElapsedMilliseconds,
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ModelHealth { State = "unreachable", Endpoint = endpoint };
        }
        catch (HttpRequestException)
        {
            return new ModelHealth { State = "unreachable", Endpoint = endpoint };
        }
    }

    private static async Task<string?> ReadModelIdAsync(HttpResponseMessage res, string? fallback)
    {
        try
        {
            await using var stream = await res.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } value)
                        return value;
                }
            }
        }
        catch (JsonException)
        {
        }
        return string.IsNullOrEmpty(fallback) ? null : fallback;
    }
}

public sealed class PanelHealthReport
{
    public required AgentHealth Agent { get; init; }
    public required ModelHealth Model { get; init; }
    public required ProcessHealth InferenceProcess { get; init; }
    public required TunnelHealth Tunnel { get; init; }
    public PanelGpuHealth? Gpu { get; init; }
    public bool SettingsDrift { get; init; }
    public required HostBridgeHealth HostBridge { get; init; }
}

public sealed class AgentHealth
{
    public required string State { get; init; }
    public bool Accepting { get; init; }
}

public sealed class ModelHealth
{
    public required string State { get; init; }
    public string? Endpoint { get; init; }
    public string? ModelId { get; init; }
    public int? LatencyMs { get; init; }
}

public sealed class ProcessHealth
{
    public required string State { get; init; }
    public string? Backend { get; init; }
}

public sealed class TunnelHealth
{
    public required string State { get; init; }
    public string? PublicEndpoint { get; init; }
}

public sealed class HostBridgeHealth
{
    public required string State { get; init; }
}

public sealed class PanelGpuHealth
{
    public string? Name { get; init; }
    public int? VramUsedMib { get; init; }
    public int? VramTotalMib { get; init; }
    public int? UtilPct { get; init; }
}

public sealed class PanelModelTest
{
    public bool Ok { get; init; }
    public string? ModelId { get; init; }
    public string? Failure { get; init; }
}

using System.Text.Json;
using OpenMono.Tools;

namespace OpenMono.Mcp;

public sealed record McpServerConfig
{
    public required string Name { get; init; }

    /// <summary>stdio server: the executable to launch. Null for a remote (URL) server.</summary>
    public string? Command { get; init; }
    public string[]? Args { get; init; }
    public Dictionary<string, string>? Env { get; init; }
    public string? WorkingDirectory { get; init; }
    public bool Enabled { get; init; } = true;

    /// <summary>Remote server endpoint; set means the server is reached over HTTP, not spawned.</summary>
    public string? Url { get; init; }

    /// <summary>Remote transport override: "http" (default for a URL) or "sse" (legacy HTTP+SSE).</summary>
    public string? Transport { get; init; }

    /// <summary>Extra request headers for a remote server.</summary>
    public Dictionary<string, string>? Headers { get; init; }

    /// <summary>Static bearer token for a remote server (settings file value).</summary>
    public string? BearerToken { get; init; }

    /// <summary>Name of the env var holding a remote server's bearer token.</summary>
    public string? TokenEnv { get; init; }

    /// <summary>Run OAuth 2.1 + PKCE against a remote server.</summary>
    public bool OAuth { get; init; }

    /// <summary>Per-request timeout in seconds for a remote server; 0 or less waits indefinitely.</summary>
    public int TimeoutSeconds { get; init; } = 30;

    /// <summary>A remote server is one configured with a URL; everything else is stdio.</summary>
    public bool IsRemote => !string.IsNullOrWhiteSpace(Url);
}

public sealed class McpServerManager : IDisposable
{
    private readonly List<IMcpClient> _clients = [];
    private readonly Action<string>? _warn;

    public McpServerManager(Action<string>? warn = null)
    {
        _warn = warn;
    }

    public async Task InitializeAsync(
        IEnumerable<McpServerConfig> servers,
        ToolRegistry toolRegistry,
        CancellationToken ct)
    {
        foreach (var config in servers.Where(s => s.Enabled))
        {
            try
            {
                IMcpClient client = config.IsRemote
                    ? await McpHttpStreamableClient.ConnectAsync(config, ct)
                    : await McpClient.ConnectAsync(config, ct);
                _clients.Add(client);

                var toolsResult = await client.ListToolsAsync(ct);
                if (toolsResult.TryGetProperty("tools", out var tools))
                {
                    foreach (var tool in tools.EnumerateArray())
                    {
                        var adapter = McpToolAdapter.FromMcpTool(tool, client);
                        toolRegistry.Register(adapter);
                    }
                }

                _warn?.Invoke($"MCP: Connected to {config.Name} — {toolsResult.GetProperty("tools").GetArrayLength()} tools");
            }
            catch (Exception ex)
            {
                _warn?.Invoke($"MCP: Failed to connect to {config.Name}: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        foreach (var client in _clients)
            client.Dispose();
        _clients.Clear();
    }
}

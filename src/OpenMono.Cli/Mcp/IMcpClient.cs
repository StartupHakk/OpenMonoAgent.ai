using System.Text.Json;

namespace OpenMono.Mcp;

/// <summary>A connected MCP server, regardless of transport (stdio or streamable HTTP).</summary>
public interface IMcpClient : IDisposable
{
    string ServerName { get; }
    bool IsRunning { get; }

    Task<JsonElement> ListToolsAsync(CancellationToken ct);
    Task<JsonElement> CallToolAsync(string name, JsonElement arguments, CancellationToken ct);
    Task<JsonElement> ListResourcesAsync(CancellationToken ct);
    Task<JsonElement> ReadResourceAsync(string uri, CancellationToken ct);
}
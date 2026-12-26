using System.Net;
using System.Text;
using System.Text.Json;

namespace OpenMono.Tests.Mcp;

/// <summary>
/// An HttpMessageHandler that answers MCP JSON-RPC requests, optionally as a streamable-HTTP
/// SSE stream, so the HTTP client can be exercised without a network.
/// </summary>
public sealed class FakeMcpHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage>? _custom;
    private readonly string? _sseResponseTemplate;
    public List<HttpRequestMessage> Requests { get; } = [];
    public List<string> Bodies { get; } = [];

    public FakeMcpHttpHandler(Func<HttpRequestMessage, HttpResponseMessage>? custom = null, string? sseResponseTemplate = null)
    {
        _custom = custom;
        _sseResponseTemplate = sseResponseTemplate;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(request);
        Bodies.Add(body);

        if (_custom is not null) return _custom(request);

        // Default behaviour: answer any JSON-RPC request with a result built from the method.
        var requestId = TryGetRequestId(body);
        var result = BuildResult(body);
        var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = requestId, result });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }

    private static string? TryGetRequestId(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("id", out var id))
                return id.ValueKind == JsonValueKind.String ? id.GetString() : id.GetRawText();
        }
        catch { }
        return null;
    }

    private static object BuildResult(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var method = doc.RootElement.TryGetProperty("method", out var m) ? m.GetString() : "";
            return method switch
            {
                "initialize" => new { protocolVersion = "2025-03-26", capabilities = new { }, serverInfo = new { name = "fake" } },
                "tools/list" => new { tools = Array.Empty<object>() },
                _ => new { },
            };
        }
        catch { return new { }; }
    }
}
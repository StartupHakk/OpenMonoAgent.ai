using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Mcp;

namespace OpenMono.Tests.Mcp;

public class McpHttpStreamableClientTests
{
    private static McpServerConfig Config(
        string url = "https://mcp.example.com/mcp",
        bool oauth = false,
        int timeoutSeconds = 30,
        string? transport = null,
        string? bearerToken = null,
        string? tokenEnv = null) => new()
    {
        Name = "test-server",
        Url = url,
        OAuth = oauth,
        TimeoutSeconds = timeoutSeconds,
        Transport = transport,
        BearerToken = bearerToken,
        TokenEnv = tokenEnv,
    };

    private static McpHttpStreamableClient Connect(FakeMcpHttpHandler handler, McpServerConfig config) =>
        McpHttpStreamableClient.ConnectAsync(config, handler, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>Extracts the JSON-RPC id from a posted body, so a fake server can echo it back.</summary>
    private static string? RequestIdOf(HttpRequestMessage request)
    {
        var body = request.Content is null ? "" : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("id", out var id))
                return id.ValueKind == JsonValueKind.String ? id.GetString() : id.GetRawText();
        }
        catch { }
        return null;
    }

    private static HttpResponseMessage JsonReply(HttpRequestMessage request, string resultJson)
    {
        var id = RequestIdOf(request) ?? "null";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{resultJson}}}", Encoding.UTF8, "application/json"),
        };
    }

    [Fact]
    public async Task Connect_RejectsNonHttpUrls()
    {
        var act = () => McpHttpStreamableClient.ConnectAsync(Config("not-a-url"), new FakeMcpHttpHandler(), CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*absolute http(s) URL*");
    }

    [Fact]
    public async Task Connect_RejectsMissingUrl()
    {
        var config = Config() with { Url = null };
        var act = () => McpHttpStreamableClient.ConnectAsync(config, new FakeMcpHttpHandler(), CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no url*");
    }

    [Fact]
    public async Task Initialize_PerformsHandshake_WithProtocol20250326()
    {
        var handler = new FakeMcpHttpHandler();
        using var client = Connect(handler, Config());

        handler.Requests.Should().HaveCount(2); // initialize + notifications/initialized

        var init = JsonDocument.Parse(handler.Bodies[0]).RootElement;
        init.GetProperty("method").GetString().Should().Be("initialize");
        init.GetProperty("params").GetProperty("protocolVersion").GetString().Should().Be("2025-03-26");
        init.GetProperty("params").GetProperty("clientInfo").GetProperty("name").GetString().Should().Be("OpenMono.ai");

        var notify = JsonDocument.Parse(handler.Bodies[1]).RootElement;
        notify.GetProperty("method").GetString().Should().Be("notifications/initialized");
        notify.TryGetProperty("id", out _).Should().BeFalse("a notification carries no id");
    }

    [Fact]
    public async Task ListTools_SendsToolsList_AndReturnsResult()
    {
        var handler = new FakeMcpHttpHandler();
        using var client = Connect(handler, Config());

        var tools = await client.ListToolsAsync(CancellationToken.None);

        handler.Requests.Last().Method.Should().Be(HttpMethod.Post);
        tools.GetProperty("tools").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task SessionId_IsCapturedAndSentOnLaterRequests()
    {
        var handler = new FakeMcpHttpHandler(request =>
        {
            var response = JsonReply(request, """{"tools":[]}""");
            response.Headers.Add("Mcp-Session-Id", "sess-123");
            return response;
        });

        using var client = Connect(handler, Config());
        await client.ListToolsAsync(CancellationToken.None);

        // The initialize POST establishes the session; later posts must carry it back.
        handler.Requests.Count(r => r.Headers.TryGetValues("Mcp-Session-Id", out _)).Should().BeGreaterThan(0);
        var last = handler.Requests[^1];
        last.Headers.GetValues("Mcp-Session-Id").Should().Contain("sess-123");
    }

    [Fact]
    public async Task StaticBearerToken_IsSentOnEveryRequest()
    {
        var handler = new FakeMcpHttpHandler();
        using var _ = Connect(handler, Config(bearerToken: "tok-abc"));

        handler.Requests.Should().NotBeEmpty();
        foreach (var request in handler.Requests)
        {
            request.Headers.Authorization.Should().NotBeNull();
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.Authorization!.Parameter.Should().Be("tok-abc");
        }
    }

    [Fact]
    public async Task TokenEnv_TakesPrecedenceOverBearerToken()
    {
        var name = $"OPENMONO_TEST_MCP_TOKEN_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(name, "env-token");
        try
        {
            var handler = new FakeMcpHttpHandler();
            using var _ = Connect(handler, Config(bearerToken: "file-token", tokenEnv: name));
            handler.Requests[0].Headers.Authorization!.Parameter.Should().Be("env-token");
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public async Task ServerError_IsSurfacedAsException()
    {
        var handler = new FakeMcpHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"error":"invalid_token"}""", Encoding.UTF8, "application/json"),
        });

        var act = () => Connect(handler, Config());
        act.Should().Throw<InvalidOperationException>().WithMessage("*401*");
    }

    [Fact]
    public async Task JsonRpcError_IsSurfacedOnTheCall()
    {
        var handler = new FakeMcpHttpHandler(request =>
        {
            var body = request.Content is null ? "" : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var id = RequestIdOf(request) ?? "null";
            // Answer initialize normally; every later request comes back as a JSON-RPC error.
            if (body.Contains("\"initialize\""))
                return JsonReply(request, """{"protocolVersion":"2025-03-26","capabilities":{}}""");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"error\":{{\"message\":\"tool not found\"}}}}", Encoding.UTF8, "application/json"),
            };
        });

        using var client = Connect(handler, Config());
        var act = () => client.CallToolAsync("nope", JsonDocument.Parse("{}").RootElement, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*tool not found*");
    }

    [Fact]
    public async Task ResponseArrivingAsSseStream_IsParsed()
    {
        var handler = new FakeMcpHttpHandler(request =>
        {
            var id = RequestIdOf(request) ?? "null";
            var sse = $"event: message\ndata: {{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"tools\":[]}}}}\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
        });

        using var client = Connect(handler, Config());
        var tools = await client.ListToolsAsync(CancellationToken.None);
        tools.GetProperty("tools").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task LegacySse_Transport_HandshakesOverTheAnnouncedEndpoint()
    {
        // The legacy transport: GET the endpoint, receive an endpoint event, POST to the URL it
        // names; the responses arrive back on the same SSE stream.
        var scripted = new ScriptedSseHandler(
            "event: endpoint\ndata: /messages?session=abc\n\n",
            """{"jsonrpc":"2.0","id":"1","result":{"protocolVersion":"2024-11-05","capabilities":{}}}""",
            """{"jsonrpc":"2.0","id":"2","result":{"tools":[]}}""");

        using var client = await McpHttpStreamableClient.ConnectAsync(Config(transport: "sse"), scripted, CancellationToken.None);

        var tools = await client.ListToolsAsync(CancellationToken.None);
        tools.GetProperty("tools").GetArrayLength().Should().Be(0);

        scripted.MessagePosts.Should().HaveCount(3); // initialize + initialized + tools/list
        scripted.MessagePosts[0].RequestUri!.AbsolutePath.Should().Be("/messages");
        scripted.MessagePosts[0].RequestUri!.Query.Should().Be("?session=abc");
    }

    [Fact]
    public async Task Timeout_ProducesATimeoutException_MentioningTheSetting()
    {
        // The server answers the handshake but never answers the request; the per-request
        // timeout must fire.
        var handler = new FakeMcpHttpHandler(request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Contains("\"initialize\""))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"jsonrpc":"2.0","id":"1","result":{"protocolVersion":"2025-03-26","capabilities":{}}}""", Encoding.UTF8, "application/json"),
                };
            // Everything else: a 202 with no body, so the request never gets a response.
            return new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = new StringContent("", Encoding.UTF8, "text/plain"),
            };
        });

        using var client = Connect(handler, Config(timeoutSeconds: 1));
        var act = () => client.ListToolsAsync(CancellationToken.None);
        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*timeout setting*");
    }

    [Fact]
    public void DisposedClient_IsNotRunning()
    {
        var handler = new FakeMcpHttpHandler();
        var client = Connect(handler, Config());
        client.IsRunning.Should().BeTrue();
        client.Dispose();
        client.IsRunning.Should().BeFalse();
    }

    /// <summary>
    /// A handler that serves the legacy HTTP+SSE transport over a duplex pipe: the GET opens an
    /// SSE stream that announces the message endpoint, then delivers one scripted response per
    /// POST as it arrives.
    /// </summary>
    private sealed class ScriptedSseHandler : HttpMessageHandler
    {
        private readonly string _handshake;
        private readonly Queue<string> _responses;
        private readonly object _gate = new();
        private Stream? _stream;
        public List<HttpRequestMessage> MessagePosts { get; } = [];

        public ScriptedSseHandler(string handshake, params string[] responses)
        {
            _handshake = handshake;
            _responses = new Queue<string>(responses);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                _stream = new BufferedDuplexStream();
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(_stream),
                };
                response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/event-stream");
                await _stream.WriteAsync(Encoding.UTF8.GetBytes(_handshake), cancellationToken);
                await _stream.FlushAsync(cancellationToken);
                return response;
            }

            // A POST: remember it, then deliver the next scripted response onto the stream.
            // Notifications carry no id and must not consume a scripted response: the real
            // server answers them with 202 and nothing on the stream. Answering one anyway
            // would shift every later response onto the wrong request.
            MessagePosts.Add(request);
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var isNotification = !body.Contains("\"id\"");

            string? json = null;
            if (!isNotification)
            {
                lock (_gate)
                {
                    json = _responses.Count > 0 ? _responses.Dequeue() : null;
                }
            }
            if (json is not null && _stream is not null)
                await WriteEventAsync(_stream, json, cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = new StringContent("", Encoding.UTF8, "text/plain"),
            };
        }

        private static async Task WriteEventAsync(Stream stream, string json, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes($"event: message\ndata: {json}\n\n");
            await stream.WriteAsync(bytes, ct);
            await stream.FlushAsync(ct);
        }
    }

    /// <summary>
    /// A simple in-memory stream the handler writes SSE events into and the client reads from.
    /// Reads block until data is available; the handler completes the stream on dispose.
    /// </summary>
    private sealed class BufferedDuplexStream : Stream
    {
        private readonly Queue<byte[]> _chunks = new();
        private byte[]? _current;
        private int _offset;
        private bool _completed;
        private readonly SemaphoreSlim _data = new(0, int.MaxValue);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (_current is not null && _offset < _current.Length)
                {
                    var count = Math.Min(buffer.Length, _current.Length - _offset);
                    _current.AsMemory(_offset, count).CopyTo(buffer);
                    _offset += count;
                    if (_offset == _current.Length) { _current = null; _offset = 0; }
                    return count;
                }

                if (_completed) return 0;

                await _data.WaitAsync(cancellationToken);
                lock (_chunks)
                {
                    if (_chunks.Count > 0) _current = _chunks.Dequeue();
                }
            }
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var copy = new byte[count];
            Array.Copy(buffer, offset, copy, 0, count);
            lock (_chunks) _chunks.Enqueue(copy);
            _data.Release();
            await Task.CompletedTask;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            var copy = buffer.ToArray();
            lock (_chunks) _chunks.Enqueue(copy);
            _data.Release();
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _completed = true;
            _data.Release();
            base.Dispose(disposing);
        }
    }
}
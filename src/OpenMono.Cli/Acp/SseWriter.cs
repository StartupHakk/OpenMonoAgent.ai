using System.Text;
using System.Text.Json;

namespace OpenMono.Acp;

public sealed class SseWriter
{
    private readonly Stream _body;
    private readonly CancellationToken _ct;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = false };
    private FanoutSink? _hub;

    public SseWriter(Stream body, CancellationToken ct)
    {
        _body = body;
        _ct = ct;
    }

    internal void Bind(FanoutSink hub) => _hub = hub;

    public async Task WriteEventAsync(string eventName, object payload)
    {
        var data = JsonSerializer.Serialize(payload, Opts);
        if (_hub is null)
        {
            var bytes = Encoding.UTF8.GetBytes($"event: {eventName}\ndata: {data}\n\n");
            await WriteRawAsync(bytes).ConfigureAwait(false);
            return;
        }

        await _hub.PublishAsync(eventName, data).ConfigureAwait(false);
    }

    /// <summary>Writes one already-recorded frame, including the <c>id:</c> line. Does not append to the log.</summary>
    public Task WriteExistingAsync(long seq, string eventName, string dataJson)
    {
        var bytes = Encoding.UTF8.GetBytes($"id: {seq}\nevent: {eventName}\ndata: {dataJson}\n\n");
        return WriteRawAsync(bytes);
    }

    public Task WriteCommentAsync(string comment)
    {
        var bytes = Encoding.UTF8.GetBytes($": {comment}\n\n");
        return WriteRawAsync(bytes);
    }

    private async Task WriteRawAsync(byte[] bytes)
    {
        await _gate.WaitAsync(_ct).ConfigureAwait(false);
        try
        {
            await _body.WriteAsync(bytes, _ct).ConfigureAwait(false);
            await _body.FlushAsync(_ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}

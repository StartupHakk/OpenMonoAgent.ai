namespace OpenMono.Acp;

/// <summary>
/// Records each SSE payload on the session log and writes it to every live subscriber.
/// Callers reach it through <see cref="SseWriter.WriteEventAsync"/>, which is how the
/// turn runner and the permission forwarder emit <c>text_delta</c>, <c>done</c>,
/// <c>error</c>, and approval events. A dropped subscriber is removed. The turn is not cancelled.
/// </summary>
public sealed class FanoutSink
{
    private readonly TurnEventLog _log;
    private readonly List<SseWriter> _subs = new();
    private readonly object _subsGate = new();
    private readonly SemaphoreSlim _publish = new(1, 1);

    public FanoutSink(TurnEventLog log) => _log = log;

    public void Add(SseWriter writer)
    {
        writer.Bind(this);
        lock (_subsGate)
            _subs.Add(writer);
    }

    public void Remove(SseWriter writer)
    {
        lock (_subsGate)
            _subs.Remove(writer);
    }

    public async Task PublishAsync(string name, string dataJson)
    {
        await _publish.WaitAsync().ConfigureAwait(false);
        try
        {
            var ev = _log.Append(name, dataJson);
            SseWriter[] subs;
            lock (_subsGate)
                subs = _subs.ToArray();

            foreach (var sub in subs)
            {
                try
                {
                    await sub.WriteExistingAsync(ev.Seq, name, dataJson).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    Remove(sub);
                }
            }
        }
        finally
        {
            _publish.Release();
        }
    }
}

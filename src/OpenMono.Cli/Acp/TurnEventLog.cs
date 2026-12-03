namespace OpenMono.Acp;

public sealed record TurnEvent(long Seq, string Name, string DataJson, DateTime Utc);

/// <summary>
/// In-memory ring of SSE events for one session. Seq starts at 1 and is not
/// reset while the process is up. The JSONL transcript stays the durable history.
/// </summary>
public sealed class TurnEventLog
{
    public const int Capacity = 2000;

    private readonly object _gate = new();
    private readonly Queue<TurnEvent> _ring = new();
    private long _next = 1;
    private long _last;

    public long LastSeq
    {
        get { lock (_gate) return _last; }
    }

    public long OldestSeq
    {
        get { lock (_gate) return OldestUnlocked(); }
    }

    public TurnEvent Append(string name, string dataJson)
    {
        lock (_gate)
        {
            var ev = new TurnEvent(_next, name, dataJson, DateTime.UtcNow);
            _next++;
            _last = ev.Seq;
            _ring.Enqueue(ev);
            while (_ring.Count > Capacity)
                _ring.Dequeue();
            Monitor.PulseAll(_gate);
            return ev;
        }
    }

    /// <summary>
    /// Events with <c>seq &gt; after</c>. Returns false when <paramref name="after"/>
    /// is older than the oldest retained seq, so the caller can answer 409.
    /// </summary>
    public bool TryReadAfter(long after, out IReadOnlyList<TurnEvent> events, out long oldestSeq)
    {
        lock (_gate)
        {
            oldestSeq = OldestUnlocked();
            if (oldestSeq > 0 && after < oldestSeq - 1)
            {
                events = Array.Empty<TurnEvent>();
                return false;
            }

            if (_ring.Count == 0)
            {
                events = Array.Empty<TurnEvent>();
                return true;
            }

            var list = new List<TurnEvent>();
            foreach (var ev in _ring)
            {
                if (ev.Seq > after)
                    list.Add(ev);
            }
            events = list;
            return true;
        }
    }

    /// <summary>
    /// Blocks until <see cref="LastSeq"/> is greater than <paramref name="after"/>,
    /// the timeout elapses, or <paramref name="ct"/> fires. True when a newer event exists.
    /// </summary>
    public bool WaitForNewer(long after, TimeSpan timeout, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_last > after) return true;
            if (ct.IsCancellationRequested) return false;

            using var reg = ct.Register(() =>
            {
                lock (_gate)
                    Monitor.PulseAll(_gate);
            });

            var start = Environment.TickCount64;
            while (_last <= after && !ct.IsCancellationRequested)
            {
                var elapsed = Environment.TickCount64 - start;
                var remaining = timeout - TimeSpan.FromMilliseconds(elapsed);
                if (remaining <= TimeSpan.Zero)
                    return _last > after;
                if (!Monitor.Wait(_gate, remaining))
                    return _last > after;
            }

            return _last > after && !ct.IsCancellationRequested;
        }
    }

    private long OldestUnlocked()
    {
        if (_ring.Count > 0) return _ring.Peek().Seq;
        return _last == 0 ? 0 : _last + 1;
    }
}

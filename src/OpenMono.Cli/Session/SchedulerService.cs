using OpenMono.Utils;

namespace OpenMono.Session;

/// <summary>
/// Background service that watches <see cref="ScheduledPromptStore"/> and hands
/// due prompts to a fire callback. The callback is expected to inject the prompt
/// into the running session (queue + wake the input loop); the scheduler itself
/// never touches the LLM.
/// </summary>
public sealed class SchedulerService : IDisposable
{
    private readonly ScheduledPromptStore _store;
    private readonly Func<ScheduledPrompt, Task> _fire;

    /// <summary>The backing store (read by /remind list and the schedule_prompt tool).</summary>
    public ScheduledPromptStore Store => _store;
    private readonly Action<ScheduledPrompt>? _onFired;
    private readonly TimeSpan _tick;
    private readonly object _lock = new();
    private readonly List<Task> _inflight = [];
    private Timer? _timer;
    private int _ticking;

    /// <summary>Set when the CLI exits so the timer stops between ticks.</summary>
    public CancellationTokenSource Cts { get; } = new();

    public SchedulerService(ScheduledPromptStore store, Func<ScheduledPrompt, Task> fire, Action<ScheduledPrompt>? onFired = null, TimeSpan? tick = null)
    {
        _store = store;
        _fire = fire;
        _onFired = onFired;
        _tick = tick ?? TimeSpan.FromSeconds(5);
    }

    public void Start()
    {
        _timer ??= new Timer(_ => TickSafe(), null, _tick, _tick);
        // Fire anything already overdue (e.g. reminders that elapsed while the
        // CLI was closed) shortly after start.
        _ = Task.Run(() => TickSafe());
    }

    private void TickSafe()
    {
        if (Cts.IsCancellationRequested) return;
        if (Interlocked.CompareExchange(ref _ticking, 1, 0) != 0) return;
        try { Tick(); }
        catch (Exception ex) { Log.Warn($"scheduler tick failed: {ex.Message}"); }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;
        foreach (var prompt in _store.Due(now))
        {
            if (Cts.IsCancellationRequested) return;

            // Advance the schedule BEFORE firing so a crash mid-fire cannot cause
            // the same prompt to fire twice in a tight loop.
            Advance(prompt, now);

            Task t;
            lock (_lock)
            {
                t = Task.Run(async () =>
                {
                    try
                    {
                        await _fire(prompt);
                        _onFired?.Invoke(prompt);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"scheduled prompt {prompt.Id} failed: {ex.Message}");
                    }
                });
                _inflight.Add(t);
                _inflight.RemoveAll(x => x.IsCompleted);
            }
        }
    }

    /// <summary>
    /// Moves a prompt to its next run (or marks it done) and persists the result.
    /// Returns the updated prompt.
    /// </summary>
    private void Advance(ScheduledPrompt prompt, DateTime now)
    {
        prompt.LastRunUtc = now;
        prompt.RunCount++;

        if (prompt.Kind == ScheduledPromptKind.OneShot)
        {
            prompt.State = ScheduledPromptState.Done;
            prompt.NextRunUtc = null;
        }
        else // Loop
        {
            if (prompt.MaxRuns is int max && prompt.RunCount >= max)
            {
                prompt.State = ScheduledPromptState.Done;
                prompt.NextRunUtc = null;
            }
            else
            {
                prompt.NextRunUtc = now.AddSeconds(prompt.IntervalSeconds ?? 0);
            }
        }

        _store.Update(prompt);
    }

    /// <summary>Schedules a new prompt (or updates an existing one) and returns it.</summary>
    public ScheduledPrompt Schedule(ScheduledPrompt prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt.Id))
            prompt.Id = "rem_" + Guid.NewGuid().ToString("N")[..8];

        if (prompt.Kind == ScheduledPromptKind.OneShot)
        {
            prompt.FireAtUtc ??= prompt.NextRunUtc;
            prompt.NextRunUtc ??= prompt.FireAtUtc;
        }
        else if (prompt.IntervalSeconds is null or <= 0)
        {
            throw new ArgumentException("Loop prompts need a positive interval.");
        }
        else
        {
            // First run is one interval from now.
            prompt.NextRunUtc ??= DateTime.UtcNow.AddSeconds(prompt.IntervalSeconds.Value);
        }

        prompt.State = ScheduledPromptState.Scheduled;
        prompt.CreatedUtc = DateTime.UtcNow;
        _store.Add(prompt);
        return prompt;
    }

    public bool Cancel(string id)
    {
        var p = _store.Find(id);
        if (p is null) return false;
        p.State = ScheduledPromptState.Cancelled;
        p.NextRunUtc = null;
        _store.Update(p);
        return true;
    }

    public bool Pause(string id)
    {
        var p = _store.Find(id);
        if (p is null || p.State != ScheduledPromptState.Scheduled) return false;
        p.State = ScheduledPromptState.Paused;
        _store.Update(p);
        return true;
    }

    public bool Resume(string id)
    {
        var p = _store.Find(id);
        if (p is null || p.State != ScheduledPromptState.Paused) return false;
        p.State = ScheduledPromptState.Scheduled;
        // Resume from now, not from the stale next-run time.
        p.NextRunUtc = p.Kind == ScheduledPromptKind.Loop
            ? DateTime.UtcNow.AddSeconds(p.IntervalSeconds ?? 0)
            : p.NextRunUtc ?? DateTime.UtcNow;
        _store.Update(p);
        return true;
    }

    public void Dispose()
    {
        Cts.Cancel();
        _timer?.Dispose();
    }
}
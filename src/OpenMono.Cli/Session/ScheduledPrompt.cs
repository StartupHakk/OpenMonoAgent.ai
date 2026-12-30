using System.Text.Json;
using System.Text.Json.Serialization;
using OpenMono.Utils;

namespace OpenMono.Session;

public enum ScheduledPromptKind
{
    /// <summary>Fire once at an absolute time (one-shot reminder).</summary>
    OneShot,
    /// <summary>Fire every <see cref="ScheduledPrompt.IntervalSeconds"/> until stopped.</summary>
    Loop,
}

public enum ScheduledPromptState
{
    Scheduled,
    Paused,
    Done,
    Cancelled,
}

/// <summary>
/// A prompt the session should run automatically at a time (one-shot) or on an
/// interval (loop). Persisted as JSON so reminders survive restarts.
/// </summary>
public sealed class ScheduledPrompt
{
    public string Id { get; set; } = "";
    public ScheduledPromptKind Kind { get; set; }
    public string Prompt { get; set; } = "";

    /// <summary>One-shot: the absolute time (UTC) to fire.</summary>
    public DateTime? FireAtUtc { get; set; }

    /// <summary>Loop: interval between runs, in seconds.</summary>
    public int? IntervalSeconds { get; set; }

    /// <summary>Loop: stop after this many runs (null = unlimited).</summary>
    public int? MaxRuns { get; set; }

    /// <summary>Loop: free-text condition the model checks after each run; it
    /// cancels the loop itself via the schedule_prompt tool when satisfied.
    /// Kept here so it can be echoed into each fired prompt.</summary>
    public string? UntilCondition { get; set; }

    public ScheduledPromptState State { get; set; } = ScheduledPromptState.Scheduled;
    public int RunCount { get; set; }
    public DateTime? LastRunUtc { get; set; }
    public DateTime? NextRunUtc { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The user-role message actually sent to the model when this prompt fires:
    /// the prompt text with a marker so the model knows it was scheduled, plus a
    /// stop-condition instruction for loops with an <see cref="UntilCondition"/>.
    /// </summary>
    public string BuildFiredMessage()
    {
        var sb = new System.Text.StringBuilder();
        if (Kind == ScheduledPromptKind.Loop)
            sb.Append($"[scheduled loop {Id}, run {RunCount}{(MaxRuns is int m ? $"/{m}" : "")}] ");
        else
            sb.Append($"[scheduled reminder {Id}] ");
        sb.Append(Prompt);
        if (!string.IsNullOrWhiteSpace(UntilCondition))
        {
            sb.Append("\n\n(This is a repeating loop. After completing the task above, check the stop condition: \"");
            sb.Append(UntilCondition);
            sb.Append($"\". If it is satisfied, call the schedule_prompt tool with action=cancel and id={Id} to stop this loop, and tell the user the loop has finished. If it is not satisfied, do nothing else — the loop will run again automatically.)");
        }
        return sb.ToString();
    }
}

/// <summary>
/// JSON persistence for <see cref="ScheduledPrompt"/> at
/// &lt;dataDir&gt;/scheduled-prompts.json. Atomic writes; corrupt files are
/// backed up and recreated rather than crashing the session.
/// </summary>
public sealed class ScheduledPromptStore
{
    private readonly object _lock = new();
    private readonly List<ScheduledPrompt> _prompts = [];
    private readonly string _path;

    public ScheduledPromptStore(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "scheduled-prompts.json");
        Load();
    }

    public IReadOnlyList<ScheduledPrompt> All
    {
        get { lock (_lock) return [.. _prompts]; }
    }

    public ScheduledPrompt? Find(string id)
    {
        lock (_lock) return _prompts.FirstOrDefault(p => p.Id == id);
    }

    public ScheduledPrompt Add(ScheduledPrompt prompt)
    {
        lock (_lock)
        {
            _prompts.Add(prompt);
            SaveLocked();
        }
        return prompt;
    }

    public void Remove(string id)
    {
        lock (_lock)
        {
            _prompts.RemoveAll(p => p.Id == id);
            SaveLocked();
        }
    }

    public void Update(ScheduledPrompt prompt)
    {
        lock (_lock)
        {
            var i = _prompts.FindIndex(p => p.Id == prompt.Id);
            if (i >= 0) _prompts[i] = prompt;
            else _prompts.Add(prompt);
            SaveLocked();
        }
    }

    /// <summary>Prompts that are due to fire at <paramref name="nowUtc"/>.</summary>
    public IReadOnlyList<ScheduledPrompt> Due(DateTime nowUtc)
    {
        lock (_lock)
        {
            return _prompts
                .Where(p => p.State == ScheduledPromptState.Scheduled
                            && p.NextRunUtc.HasValue
                            && p.NextRunUtc.Value <= nowUtc)
                .OrderBy(p => p.NextRunUtc)
                .ToList();
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private void Load()
    {
        if (!File.Exists(_path)) return;
        try
        {
            var json = File.ReadAllText(_path);
            var list = JsonSerializer.Deserialize<List<ScheduledPrompt>>(json, JsonOpts);
            if (list is not null)
            {
                lock (_lock) _prompts.AddRange(list);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"scheduled-prompts.json corrupt, starting fresh: {ex.Message}");
            try { File.Move(_path, _path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), overwrite: true); }
            catch { /* best effort */ }
        }
    }

    private void SaveLocked()
    {
        try
        {
            var json = JsonSerializer.Serialize(_prompts, JsonOpts);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn($"failed to save scheduled prompts: {ex.Message}");
        }
    }
}
using System.Text;
using System.Text.Json;
using OpenMono.Config;

namespace OpenMono.Session;

/// <summary>
/// Per-session, append-only archive of the history compaction removed:
/// <c>&lt;sessions&gt;/&lt;yyyy-MM-dd&gt;_&lt;session id&gt;.archive.jsonl</c>, next to the session file.
/// Each compaction appends one <c>{"type":"compaction", "compaction": n, ...}</c> marker line
/// (time, reason, turn, message counts, summary, folded checkpoints, artifact ids) followed by one
/// <c>{"type":"message", "compaction": n, "index": i, "message": {...}}</c> line per removed message
/// (<c>index</c> is its position in the history before that compaction). Lines are never rewritten.
/// </summary>
public static class SessionArchive
{
    public const string FileSuffix = ".archive.jsonl";

    public static string FileName(SessionState session) => $"{session.StartedAt:yyyy-MM-dd}_{session.Id}{FileSuffix}";

    internal sealed record MarkerLine
    {
        public string Type { get; init; } = "compaction";
        public int Compaction { get; init; }
        public DateTime ArchivedAt { get; init; }
        public string Reason { get; init; } = "auto";
        public int TurnIndex { get; init; }
        public int MessagesBefore { get; init; }
        public int MessagesAfter { get; init; }
        public int ArchivedMessages { get; init; }
        public string? Summary { get; init; }
        public List<CheckpointEntry> Checkpoints { get; init; } = [];
        public List<string> ArtifactIds { get; init; } = [];
    }

    internal sealed record MessageLine
    {
        public string Type { get; init; } = "message";
        public int Compaction { get; init; }
        public int Index { get; init; }
        public Message? Message { get; init; }
    }

    private sealed record TypeProbe { public string? Type { get; init; } public int Compaction { get; init; } }

    /// <summary>One archived compaction read back from the file.</summary>
    public sealed record Compaction(int Number, CompactionArchiveEntry Entry);

    /// <summary>Appends <paramref name="entries"/> in one write; numbering continues from the file.</summary>
    public static async Task AppendAsync(string path, IReadOnlyList<CompactionArchiveEntry> entries, CancellationToken ct)
    {
        if (entries.Count == 0) return;
        var next = File.Exists(path) ? (await ReadAsync(path, ct)).Select(c => c.Number).DefaultIfEmpty(0).Max() + 1 : 1;

        var sb = new StringBuilder();
        foreach (var e in entries)
        {
            sb.Append(JsonSerializer.Serialize(new MarkerLine
            {
                Compaction = next,
                ArchivedAt = e.ArchivedAt,
                Reason = e.Reason,
                TurnIndex = e.TurnIndex,
                MessagesBefore = e.MessagesBefore,
                MessagesAfter = e.MessagesAfter,
                ArchivedMessages = e.Messages.Count,
                Summary = e.Summary,
                Checkpoints = e.Checkpoints,
                ArtifactIds = e.ArtifactIds,
            }, JsonOptions.Default)).Append('\n');
            foreach (var m in e.Messages)
                sb.Append(JsonSerializer.Serialize(new MessageLine { Compaction = next, Index = m.Index, Message = m.Message }, JsonOptions.Default)).Append('\n');
            next++;
        }
        await File.AppendAllTextAsync(path, sb.ToString(), ct);
    }

    /// <summary>Reads every archived compaction, oldest first. A corrupt line is skipped.</summary>
    public static async Task<List<Compaction>> ReadAsync(string path, CancellationToken ct)
    {
        var result = new List<Compaction>();
        if (!File.Exists(path)) return result;

        var byNumber = new Dictionary<int, (MarkerLine Marker, List<ArchivedMessage> Messages)>();
        foreach (var line in await File.ReadAllLinesAsync(path, ct))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var probe = JsonSerializer.Deserialize<TypeProbe>(line, JsonOptions.Default);
                if (probe?.Type == "compaction")
                {
                    var marker = JsonSerializer.Deserialize<MarkerLine>(line, JsonOptions.Default)!;
                    byNumber[marker.Compaction] = (marker, []);
                }
                else if (probe?.Type == "message" && byNumber.TryGetValue(probe.Compaction, out var slot))
                {
                    var m = JsonSerializer.Deserialize<MessageLine>(line, JsonOptions.Default);
                    if (m?.Message is not null) slot.Messages.Add(new ArchivedMessage(m.Index, m.Message));
                }
            }
            catch (JsonException ex)
            {
                OpenMono.Utils.Log.Warn($"Skipped a corrupt session archive line: {ex.Message}");
            }
        }

        foreach (var (number, (marker, messages)) in byNumber.OrderBy(kv => kv.Key))
        {
            result.Add(new Compaction(number, new CompactionArchiveEntry
            {
                ArchivedAt = marker.ArchivedAt,
                Reason = marker.Reason,
                TurnIndex = marker.TurnIndex,
                MessagesBefore = marker.MessagesBefore,
                MessagesAfter = marker.MessagesAfter,
                Summary = marker.Summary,
                Messages = messages,
                Checkpoints = marker.Checkpoints,
                ArtifactIds = marker.ArtifactIds,
            }));
        }
        return result;
    }
}

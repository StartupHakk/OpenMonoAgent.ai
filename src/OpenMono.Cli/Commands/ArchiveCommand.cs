using System.Text;
using OpenMono.Session;
using OpenMono.Tui.Export;

namespace OpenMono.Commands;

/// <summary>
/// Lists or exports the history compaction removed from this session (see <see cref="SessionArchive"/>).
/// <c>/archive</c> lists the archived compactions; <c>/archive export [n|all] [markdown|json|html] [path]</c>
/// writes the archived messages of compaction n (default: all) to a file.
/// </summary>
public sealed class ArchiveCommand : ICommand
{
    public string Name => "archive";
    public string Description => "List or export the conversation history earlier compactions archived";
    public CommandType Type => CommandType.Local;

    public async Task ExecuteAsync(string[] args, CommandContext context, CancellationToken ct)
    {
        var session = context.Session;
        var manager = new SessionManager(context.Config);
        // Compactions not yet saved go to the archive file first.
        if (session.PendingArchive.Count > 0)
            await manager.SaveAsync(session, ct);

        var archive = await manager.LoadArchiveAsync(session.Id, ct);
        var path = manager.ArchivePath(session);
        if (archive.Count == 0)
        {
            context.Renderer.WriteInfo("Nothing archived — this session has not been compacted.");
            return;
        }

        if (args.Length == 0 || args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            context.Renderer.WriteInfo(Describe(archive, path));
            return;
        }

        if (!args[0].Equals("export", StringComparison.OrdinalIgnoreCase))
        {
            context.Renderer.WriteWarning("Usage: /archive [list] | /archive export [n|all] [markdown|json|html] [path]");
            return;
        }

        var rest = args.Skip(1).ToList();
        List<SessionArchive.Compaction> selected = archive;
        if (rest.Count > 0 && int.TryParse(rest[0], out var n))
        {
            selected = archive.Where(c => c.Number == n).ToList();
            if (selected.Count == 0)
            {
                context.Renderer.WriteWarning($"No compaction #{n} in the archive (1–{archive.Max(c => c.Number)}).");
                return;
            }
            rest.RemoveAt(0);
        }
        else if (rest.Count > 0 && rest[0].Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            rest.RemoveAt(0);
        }

        var format = rest.Count > 0 ? rest[0].ToLowerInvariant() : "markdown";
        var extension = format switch { "json" => "json", "html" => "html", "md" or "markdown" => "md", _ => null };
        if (extension is null)
        {
            context.Renderer.WriteWarning($"Unknown format: {format}. Use: markdown, json, or html");
            return;
        }

        string outputPath;
        if (rest.Count > 1)
        {
            outputPath = rest[1].StartsWith('~')
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), rest[1][1..].TrimStart('/'))
                : rest[1];
        }
        else
        {
            var exportDir = Path.Combine(context.Config.DataDirectory, "exports");
            var suffix = selected.Count == 1 && selected.Count != archive.Count ? $"-{selected[0].Number}" : "";
            outputPath = Path.Combine(exportDir, $"session-{session.Id}-archive{suffix}.{extension}");
        }
        if (Path.GetDirectoryName(outputPath) is { Length: > 0 } dir)
            Directory.CreateDirectory(dir);

        var view = ToSession(session, selected);
        var content = extension switch
        {
            "json" => JsonExporter.Export(view),
            "html" => HtmlExporter.Export(view),
            _ => MarkdownExporter.Export(view),
        };
        await File.WriteAllTextAsync(outputPath, content, ct);
        context.Renderer.WriteInfo($"Exported {view.Messages.Count} archived messages to: {outputPath}");
    }

    internal static string Describe(IReadOnlyList<SessionArchive.Compaction> archive, string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Session archive: {path}");
        foreach (var c in archive)
        {
            var e = c.Entry;
            sb.AppendLine($"  #{c.Number}  {e.ArchivedAt:yyyy-MM-dd HH:mm} UTC  ({e.Reason}, turn {e.TurnIndex})  " +
                          $"{e.Messages.Count} messages archived, {e.Checkpoints.Count} checkpoints, {e.ArtifactIds.Count} saved outputs");
        }
        sb.Append("Export with: /archive export [n|all] [markdown|json|html] [path]");
        return sb.ToString();
    }

    /// <summary>A read-only session view holding the archived messages, oldest compaction first.</summary>
    internal static SessionState ToSession(SessionState live, IEnumerable<SessionArchive.Compaction> compactions)
    {
        var view = new SessionState { Id = live.Id, StartedAt = live.StartedAt, Model = live.Model };
        foreach (var c in compactions)
            foreach (var m in c.Entry.Messages.OrderBy(m => m.Index))
                view.AddMessage(m.Message);
        return view;
    }
}

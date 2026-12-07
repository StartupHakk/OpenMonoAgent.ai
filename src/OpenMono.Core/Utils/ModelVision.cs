using OpenMono.Session;

namespace OpenMono.Utils;

public enum VisionState
{
    /// <summary>The server didn't say (older server, probe failed, never probed).</summary>
    Unknown,
    Yes,
    No,
}

/// <summary>
/// What each inference server says about image input, keyed by (endpoint, model).
/// Fed by the <c>/props</c> probe (<c>modalities.vision</c>, via
/// <see cref="ReasoningCapabilityCache"/>) and by recovery when a server rejects
/// an image request. Process-wide so every <c>OpenAiCompatClient</c> can consult
/// it without being wired to the config. "Unknown" is never treated as "No".
/// </summary>
public static class ModelVision
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, VisionState> ByModel = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, VisionState> ByEndpoint = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, HashSet<string>> ModelsSeen = new(StringComparer.OrdinalIgnoreCase);

    private static string Ep(string endpoint) => LoopbackAlias.Apply(endpoint ?? "").TrimEnd('/');

    /// <summary>Record the /props result. A null <paramref name="vision"/> (unreported) clears the entry.</summary>
    public static void Record(string endpoint, string? model, bool? vision)
    {
        var ep = Ep(endpoint);
        lock (Gate)
        {
            var key = ep + "|" + (model ?? "");
            if (vision is null)
            {
                ByModel.Remove(key);
                if (ModelsSeen.TryGetValue(ep, out var seenSet))
                {
                    seenSet.Remove(model ?? "");
                    if (seenSet.Count == 0) { ModelsSeen.Remove(ep); ByEndpoint.Remove(ep); }
                }
                return;
            }
            var state = vision.Value ? VisionState.Yes : VisionState.No;
            ByModel[key] = state;
            ByEndpoint[ep] = state;
            if (!ModelsSeen.TryGetValue(ep, out var set))
                ModelsSeen[ep] = set = new(StringComparer.OrdinalIgnoreCase);
            set.Add(model ?? "");
        }
    }

    /// <summary>The server rejected image input outright: remember it for this (endpoint, model).</summary>
    public static void MarkUnsupported(string endpoint, string? model) => Record(endpoint, model, false);

    /// <summary>
    /// State for (endpoint, model). Exact model entry first; otherwise the
    /// endpoint-level answer, but only when the endpoint has been seen serving a
    /// single model (a llama-server serves one) — never guess across models.
    /// </summary>
    public static VisionState Get(string endpoint, string? model)
    {
        var ep = Ep(endpoint);
        lock (Gate)
        {
            if (ByModel.TryGetValue(ep + "|" + (model ?? ""), out var exact))
                return exact;
            if (ModelsSeen.TryGetValue(ep, out var seen) && seen.Count == 1
                && ByEndpoint.TryGetValue(ep, out var byEp))
                return byEp;
            return VisionState.Unknown;
        }
    }

    /// <summary>Test hook.</summary>
    public static void Reset()
    {
        lock (Gate) { ByModel.Clear(); ByEndpoint.Clear(); ModelsSeen.Clear(); }
    }

    // ---- text-only substitution -------------------------------------------------

    public const string ImageNote =
        "[An image was attached here, but the current model can't see images (its server has no vision projector), so the image was not sent.]";

    public static int CountImages(IReadOnlyList<Message> messages)
        => messages.Sum(m => m.ContentParts?.Count(p => p is ImagePart) ?? 0);

    public static IReadOnlyList<ContentPart> ReplaceImages(IReadOnlyList<ContentPart> parts)
        => parts.Select(p => p is ImagePart ? new TextPart(ImageNote) : p).ToList();

    /// <summary>Copy of the list with every image part swapped for a short text note; history is untouched.</summary>
    public static IReadOnlyList<Message> ReplaceImages(IReadOnlyList<Message> messages)
        => messages.Select(m => m.ContentParts is { Count: > 0 } parts && parts.Any(p => p is ImagePart)
            ? m with { ContentParts = ReplaceImages(parts) }
            : m).ToList();

    public static string NoticeForUser(int imageCount)
        => (imageCount == 1 ? "1 image was" : $"{imageCount} images were")
           + " not sent: this model can't see images (llama-server was started without a vision projector, --mmproj). "
           + "The model only got a note that an image was attached. Load a vision-capable model or add --mmproj to the server to use images.";
}

namespace OpenMono.Session;

/// <summary>
/// Recognises harness-injected steering messages (User role, model-directed) so that
/// transcript views can hide them. New messages carry <see cref="Message.IsInternal"/>;
/// the text patterns below cover sessions written before the flag existed.
/// </summary>
public static class InternalNotices
{
    /// <summary>Start of every bracketed steering note ("[System: ...]").</summary>
    public const string SystemNotePrefix = "[System: ";

    // Leads of the notes the harness has written, for sessions saved before the flag. Some are
    // multi-line (the doom-loop note appends the repeating pattern), so they match on the lead.
    private static readonly string[] KnownLeads =
    [
        "[System: Explore budget",
        "[System: Post-success wrap-up",
        "[System: Doom loop",
        "[System: Playbook '",
        "[System: The generation stream reset",
        "[System: Your previous response",
    ];

    /// <summary>
    /// True for a legacy (unflagged) steering note: it opens with one of the known leads, or it is
    /// a single-line "[System: ...]" block. Multi-line or unbracketed user text is never matched
    /// by the generic rule.
    /// </summary>
    public static bool LooksLikeSystemNote(string? content)
    {
        if (string.IsNullOrEmpty(content)) return false;
        var t = content.Trim();
        if (!t.StartsWith(SystemNotePrefix, StringComparison.Ordinal)) return false;
        foreach (var lead in KnownLeads)
            if (t.StartsWith(lead, StringComparison.Ordinal)) return true;
        return t.EndsWith(']') && t.IndexOfAny(['\n', '\r']) < 0;
    }

    /// <summary>True when the message is injected steering that must not render as chat.</summary>
    public static bool IsInternal(Message m) =>
        m.Role == MessageRole.User
        && (m.IsInternal
            || LooksLikeSystemNote(m.Content)
            || ModeInstructions.IsStateNotice(m.Content));

    /// <summary>A User-role steering note for the model, flagged so transcripts hide it.</summary>
    public static Message Note(string content) =>
        new() { Role = MessageRole.User, Content = content, IsInternal = true };
}

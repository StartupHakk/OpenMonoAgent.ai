using System.Collections.Concurrent;

namespace OpenMono.Cli.Git;

/// <summary>
/// Outcome of a use-time SSH passphrase collection for one (session, profile):
/// either an UNLOCKED verified passphrase, or a REFUSAL (the user cancelled or
/// failed verification) carrying the honest text the model must receive. Mirrors
/// <c>ElevationGrant</c>. Nothing here is ever logged or persisted.
/// </summary>
public sealed record SshPassphraseGrant(string? Passphrase, string? Failure)
{
    public static SshPassphraseGrant Unlocked(string passphrase) => new(passphrase, null);
    public static SshPassphraseGrant Refused(string modelMessage) => new(null, modelMessage);
    public bool IsUnlocked => Passphrase is not null;
}

/// <summary>
/// Ephemeral, in-memory holder for SSH key passphrases collected at use-time
/// (never read from settings.json, never serialized to session meta or disk).
/// Mirrors <c>HostElevationRegistry</c> but is SESSION-SCOPED, not one-shot: a
/// verified passphrase is kept for the rest of the session so the user is not
/// re-prompted on every git command. Keyed by (sessionId, profileName) so
/// switching git profiles never reuses another profile's passphrase.
///
/// A REFUSAL is one-shot: <see cref="Peek"/> consumes it so the next git command
/// re-prompts, while an UNLOCKED grant stays (session-scoped, D1). The passphrase
/// is a managed string (.NET cannot zero it); we never log it and never hand it to
/// the model, and its lifetime is bounded to the agent process (the container).
/// </summary>
public static class SessionSecretRegistry
{
    private static readonly ConcurrentDictionary<(string Session, string Profile), SshPassphraseGrant> _grants = new();

    private static string Key(string profile) => profile.Trim();

    public static void Attach(string sessionId, string profile, SshPassphraseGrant grant)
        => _grants[(sessionId, Key(profile))] = grant;

    /// <summary>Peek the grant for (session, profile). An UNLOCKED grant is left in
    /// place (covers the whole session); a REFUSAL is consumed so the next command
    /// re-prompts. Returns null when nothing is pending/unlocked.</summary>
    public static SshPassphraseGrant? Peek(string sessionId, string profile)
    {
        if (!_grants.TryGetValue((sessionId, Key(profile)), out var g))
            return null;
        if (!g.IsUnlocked)
            _grants.TryRemove((sessionId, Key(profile)), out _); // one-shot refusal
        return g;
    }

    /// <summary>Whether this (session, profile) already holds an UNLOCKED
    /// passphrase — used to skip a redundant prompt mid-session.</summary>
    public static bool IsUnlocked(string sessionId, string profile)
        => _grants.TryGetValue((sessionId, Key(profile)), out var g) && g.IsUnlocked;

    public static void Clear(string sessionId, string profile)
        => _grants.TryRemove((sessionId, Key(profile)), out _);

    public static void ClearSession(string sessionId)
    {
        foreach (var key in _grants.Keys)
            if (key.Session == sessionId)
                _grants.TryRemove(key, out _);
    }

    public static void ClearAll() => _grants.Clear();
}
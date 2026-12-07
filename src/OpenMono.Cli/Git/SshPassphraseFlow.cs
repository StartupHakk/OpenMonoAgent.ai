namespace OpenMono.Cli.Git;

/// <summary>
/// The SSH key passphrase attempt loop for the TUI / operator surface. Mirrors
/// <c>SudoAttemptFlow</c>: runs entirely inside one tool call, so the conversation
/// loop NEVER resumes between attempts. Each submit — including empty — is verified
/// with <c>ssh-keygen -y -f &lt;key&gt;</c> (passphrase via SSH_ASKPASS, never argv); at most
/// <see cref="MaxAttempts"/> total; a cancel ends immediately; success hands back the
/// VERIFIED passphrase so it can be held in memory for the rest of the session
/// (session-scoped, unlike sudo's one-shot). The char copy is wiped on every path.
/// </summary>
public sealed record SshPassphraseFlow(bool Verified, string? Passphrase, string? ModelMessage)
{
    public const int MaxAttempts = 3;

    public static async Task<SshPassphraseFlow> RunAsync(
        Func<string, CancellationToken, Task<char[]?>>? askSecret,
        string keyPath,
        string profileName,
        CancellationToken ct)
    {
        if (askSecret is null)
            return new(false, null,
                $"The git SSH key for profile '{profileName}' is passphrase-protected and this session has no " +
                "interactive passphrase prompt — the git command did NOT run. Do NOT retry. Ask the user to unlock " +
                "the key (ssh-add) or switch git profiles with /git.");

        var banner = "";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var chars = await askSecret(
                $"SSH key passphrase ({profileName}) — attempt {attempt}/{MaxAttempts}{banner}", ct);
            if (chars is null)
                return new(false, null,
                    $"The user cancelled the SSH key passphrase prompt for profile '{profileName}' (no passphrase " +
                    "was submitted). The git command did NOT run. Do NOT retry this call — ask the user how to " +
                    "proceed, or switch git profiles with /git.");

            var pass = new string(chars);
            try
            {
                if (GitAuthApplier.VerifyPassphrase(keyPath, pass))
                    return new(true, pass, null);

                banner = pass.Length == 0
                    ? " — previous attempt was empty"
                    : " — previous passphrase was rejected";
            }
            finally
            {
                Array.Clear(chars, 0, chars.Length);
            }
        }

        return new(false, null,
            $"SSH key unlock failed after {MaxAttempts} attempts for profile '{profileName}' — the git command did " +
            "NOT run and any passphrase material was wiped. Do NOT retry this call. Ask the user to re-check the " +
            "key, or switch git profiles with /git.");
    }
}
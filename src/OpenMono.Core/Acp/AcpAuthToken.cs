using System.Security.Cryptography;
using System.Text;
using OpenMono.Config;

namespace OpenMono.Acp;

/// <summary>
/// Per-run bearer token for the ACP server. Every server start generates a fresh
/// random token (<see cref="RandomNumberGenerator"/>, 24 bytes, hex) and writes it
/// owner-only (0600) to <c>acp.token</c> in a token directory that belongs to that
/// one container:
/// <list type="bullet">
///   <item><see cref="DirEnvVar"/> — set by the launcher / extension / host bridge to a
///   per-container bind mount (<see cref="ContainerMountPath"/>), whose host side is
///   <see cref="HostDirForPort"/> for the container's published ACP port;</item>
///   <item>otherwise <see cref="HostDirForPort"/> for the server's own port, which inside
///   a container is container-private (that path is never mounted).</item>
/// </list>
/// The token never goes into the shared data dir (<c>~/.openmono</c>, mounted into
/// every container) nor into an environment variable, so one container's token is
/// useless against another, and a restart invalidates the previous token.
/// Clients read it with <see cref="TryReadForPort"/> and keep it in memory only.
/// The retired shared <c>~/.openmono/acp.token</c> is neither read nor touched.
/// Comparison is constant-time.
/// </summary>
public sealed class AcpAuthToken
{
    public const string FileName = "acp.token";

    /// <summary>Directory (not the token) for this run's token file. Set by whoever starts
    /// the container, pointing at its per-container mount.</summary>
    public const string DirEnvVar = "OPENMONO_ACP_TOKEN_DIR";

    /// <summary>Where launchers mount the per-container token directory.</summary>
    public const string ContainerMountPath = "/run/openmono/acp";

    /// <summary>Retired: tokens are no longer accepted from the environment. A set value is
    /// ignored with a warning (it never includes the value).</summary>
    public const string LegacyEnvVar = "OPENMONO_ACP_TOKEN";

    public string Value { get; }
    public string Path { get; }

    private AcpAuthToken(string value, string path)
    {
        Value = value;
        Path = path;
    }

    /// <summary>Shared data dir (<c>OPENMONO_DATA_DIR</c> or <c>~/.openmono</c>).</summary>
    public static string DefaultDirectory()
    {
        var over = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(over))
            return over;
        return System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".openmono");
    }

    /// <summary>The retired shared token file in a data dir. Only used to say it is unused.</summary>
    public static string LegacyPathFor(string dataDirectory)
        => System.IO.Path.Combine(dataDirectory, FileName);

    /// <summary>
    /// Root of the per-container token directories on this machine:
    /// <c>$XDG_STATE_HOME/openmono/acp</c> (default <c>~/.local/state/openmono/acp</c>) —
    /// outside <c>~/.openmono</c>, so no container ever sees another's directory.
    /// </summary>
    public static string StateRoot()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        var root = !string.IsNullOrWhiteSpace(xdg) && System.IO.Path.IsPathRooted(xdg)
            ? xdg
            : System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
        return System.IO.Path.Combine(root, "openmono", "acp");
    }

    /// <summary>Token directory for the agent published on host port <paramref name="port"/>.</summary>
    public static string HostDirForPort(int port)
        => System.IO.Path.Combine(StateRoot(), $"port-{port}");

    /// <summary>
    /// Server side: generate this run's token and write it to the token directory —
    /// <paramref name="directory"/> when given, else <see cref="DirEnvVar"/>, else
    /// <see cref="HostDirForPort"/>(<paramref name="port"/>). Always a new value: a
    /// restart rotates the token.
    /// </summary>
    public static AcpAuthToken CreateForRun(int port, string? directory = null,
        string? legacyDataDirectory = null, Action<string>? info = null, Action<string>? warn = null)
    {
        var dir = ResolveDirectory(port, directory);
        var value = Generate();
        var path = System.IO.Path.Combine(dir, FileName);
        try
        {
            WritePrivate(path, value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // e.g. a container user without a writable home. Fall back to a fresh private
            // temp directory so the server still starts; clients on the host then cannot
            // read the token, which fails closed.
            var fallback = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"openmono-acp-{Guid.NewGuid():N}");
            warn?.Invoke($"Could not write the ACP token under {dir} ({ex.GetType().Name}); using {fallback} instead.");
            path = System.IO.Path.Combine(fallback, FileName);
            WritePrivate(path, value);
        }

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(LegacyEnvVar)))
            warn?.Invoke($"{LegacyEnvVar} is set but no longer used: the ACP token is generated per container " +
                         $"start and written to {path}. Unset {LegacyEnvVar}.");
        if (legacyDataDirectory is not null && File.Exists(LegacyPathFor(legacyDataDirectory)))
            info?.Invoke($"The shared {LegacyPathFor(legacyDataDirectory)} is no longer used (ACP tokens are " +
                         "per container now). It was left untouched; delete it once no older client needs it.");
        return new AcpAuthToken(value, path);
    }

    /// <summary>The token directory <see cref="CreateForRun"/> uses for these inputs.</summary>
    public static string ResolveDirectory(int port, string? directory = null)
        => !string.IsNullOrWhiteSpace(directory) ? directory
            : Environment.GetEnvironmentVariable(DirEnvVar) is { Length: > 0 } fromEnv ? fromEnv
            : HostDirForPort(port);

    /// <summary>Client side: the token of the agent published on <paramref name="port"/>,
    /// or null when that agent has not written one (yet). Never creates anything.</summary>
    public static string? TryReadForPort(int port) => TryReadFile(System.IO.Path.Combine(HostDirForPort(port), FileName));

    /// <summary>Client side, by ACP base URL (<c>http://127.0.0.1:PORT</c>).</summary>
    public static string? TryReadForEndpoint(string baseUrl)
        => Uri.TryCreate(baseUrl, UriKind.Absolute, out var u) ? TryReadForPort(u.Port) : null;

    internal static string? TryReadFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var value = File.ReadAllText(path).Trim();
            return value.Length > 0 ? value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Host side, before starting a container: create its token directory owner-only
    /// (0700) so Docker does not create the bind-mount source root-owned. Any token left
    /// by a previous run is removed; the agent writes a fresh one on start.
    /// </summary>
    public static string PrepareHostDirForPort(int port)
    {
        var dir = HostDirForPort(port);
        CreatePrivateDirectory(dir);
        try { File.Delete(System.IO.Path.Combine(dir, FileName)); } catch (IOException) { }
        return dir;
    }

    /// <summary>24 random bytes, hex-encoded. Same shape as the host daemon's <c>NewToken</c>.</summary>
    public static string Generate()
    {
        var bytes = new byte[24];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes);
    }

    public bool Matches(string? provided)
    {
        if (string.IsNullOrEmpty(provided))
            return false;

        var expected = Encoding.UTF8.GetBytes(Value);
        var actual = Encoding.UTF8.GetBytes(provided);
        if (expected.Length != actual.Length)
        {
            // Still run a fixed-time compare so a length mismatch is not an early return
            // before any comparison work. The result is discarded.
            CryptographicOperations.FixedTimeEquals(expected, expected);
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static void CreatePrivateDirectory(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            return;
        }
        Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception)
        {
            // Best-effort (e.g. a bind mount owned by another uid); the file itself is 0600.
        }
    }

    private static void WritePrivate(string path, string value)
    {
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            CreatePrivateDirectory(dir);
        ConfigStore.WriteAtomicPrivate(path, value + "\n");
        Tighten(path);
    }

    private static void Tighten(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception)
        {
            // Best-effort; the atomic write already created the file 0600.
        }
    }
}

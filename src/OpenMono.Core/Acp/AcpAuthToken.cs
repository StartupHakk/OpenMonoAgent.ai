using System.Security.Cryptography;
using System.Text;
using OpenMono.Config;

namespace OpenMono.Acp;

/// <summary>
/// Per-install bearer token for the ACP server. Generation matches the host
/// daemon's session token (<see cref="RandomNumberGenerator"/>, 24 bytes, hex).
/// The token is stored owner-only (0600) next to the other <c>~/.openmono</c>
/// files. Comparison is constant-time.
/// </summary>
public sealed class AcpAuthToken
{
    public const string FileName = "acp.token";

    /// <summary>
    /// When set and the token file does not exist yet, this value is written
    /// to the file and used. An existing file always wins so the editor and
    /// the server cannot drift; when the two differ a warning is logged
    /// (it never includes either value).
    /// </summary>
    public const string EnvVar = "OPENMONO_ACP_TOKEN";

    public string Value { get; }
    public string Path { get; }

    private AcpAuthToken(string value, string path)
    {
        Value = value;
        Path = path;
    }

    public static string DefaultDirectory()
    {
        var over = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(over))
            return over;
        return System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".openmono");
    }

    public static string PathFor(string dataDirectory)
        => System.IO.Path.Combine(dataDirectory, FileName);

    /// <summary>
    /// Load the install token, creating it when missing. Never returns an empty token.
    /// </summary>
    public static AcpAuthToken LoadOrCreate(string dataDirectory)
        => LoadOrCreate(dataDirectory, OpenMono.Utils.Log.Warn);

    /// <param name="warn">Receives a warning when <see cref="EnvVar"/> is set but differs
    /// from an existing token file. The message names the variable and the file only.</param>
    public static AcpAuthToken LoadOrCreate(string dataDirectory, Action<string>? warn)
    {
        var path = PathFor(dataDirectory);
        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path).Trim();
            if (existing.Length > 0)
            {
                Tighten(path);
                var token = new AcpAuthToken(existing, path);
                var envToken = Environment.GetEnvironmentVariable(EnvVar);
                if (!string.IsNullOrWhiteSpace(envToken) && !token.Matches(envToken.Trim()))
                    warn?.Invoke($"{EnvVar} is set but differs from the existing token file {path}; the file wins. " +
                                 $"Unset {EnvVar}, or delete the file to have it seeded from the variable on the next start.");
                return token;
            }
        }

        var env = Environment.GetEnvironmentVariable(EnvVar);
        var created = string.IsNullOrWhiteSpace(env) ? Generate() : env.Trim();
        WritePrivate(path, created);
        return new AcpAuthToken(created, path);
    }

    /// <summary>
    /// Read the token the server would accept, without creating one.
    /// Clients (the host bridge, and the editor extension) use this.
    /// </summary>
    public static string? TryReadInstalled(string? dataDirectory = null)
    {
        var path = PathFor(dataDirectory ?? DefaultDirectory());
        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path).Trim();
            if (existing.Length > 0)
                return existing;
        }

        var env = Environment.GetEnvironmentVariable(EnvVar);
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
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

    private static void WritePrivate(string path, string value)
    {
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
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
            // Best-effort, same as the host-bridge config tightener. The create
            // path already opened the file 0600.
        }
    }
}

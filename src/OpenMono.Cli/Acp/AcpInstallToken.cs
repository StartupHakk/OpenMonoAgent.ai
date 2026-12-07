using System.Security.Cryptography;
using OpenMono.Config;

namespace OpenMono.Acp;

/// <summary>
/// Per-install bearer for the ACP HTTP API. The same value is reused across
/// restarts from <c>{dataDir}/acp.token</c> (0600). <c>OPENMONO_ACP_TOKEN</c>
/// overrides the file for this process and is not written back.
/// </summary>
public static class AcpInstallToken
{
    public const string FileName = "acp.token";
    public const string EnvVar = "OPENMONO_ACP_TOKEN";

    public static string Ensure(string dataDirectory)
    {
        var fromEnv = Environment.GetEnvironmentVariable(EnvVar);
        if (!string.IsNullOrWhiteSpace(fromEnv))
            return fromEnv.Trim();

        Directory.CreateDirectory(dataDirectory);
        var path = Path.Combine(dataDirectory, FileName);
        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path).Trim();
            if (existing.Length >= 32)
                return existing;
        }

        var bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        var token = Convert.ToHexString(bytes).ToLowerInvariant();
        ConfigStore.WriteAtomicPrivate(path, token + "\n");
        return token;
    }
}

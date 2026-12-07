namespace OpenMono.Permissions;

public static class PathGuard
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static readonly string[] ProtectedDirs =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aws"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kube"),
    ];

    private static readonly string[] ProtectedFileNames =
    [
        ".gitconfig",
        ".netrc",
        ".npmrc",
        ".pypirc",
        "credentials",
        "id_rsa", "id_rsa.pub",
        "id_ed25519", "id_ed25519.pub",
        "id_ecdsa", "id_ecdsa.pub",
        "id_dsa", "id_dsa.pub",
    ];

    public static string? Validate(string resolvedPath, string workingDirectory)
    {

        if (IsUncPath(resolvedPath))
            return $"Access denied: UNC paths are not allowed ('{resolvedPath}').";

        if (IsDeviceFile(resolvedPath))
            return $"Access denied: device files cannot be accessed ('{resolvedPath}').";

        if (IsProtectedFile(resolvedPath))
            return $"Access denied: '{resolvedPath}' is a protected credential or configuration file.";

        if (IsWithinScratch(resolvedPath))
            return null; // ephemeral scratch — see IsWithinScratch

        if (!IsWithinWorkspace(resolvedPath, workingDirectory))
            return $"Access denied: '{resolvedPath}' is outside the workspace ('{workingDirectory}'). " +
                   "The agent can only access files within its working directory or the temp scratch dir.";

        return null;
    }

    public static string? ValidateDirectory(string resolvedPath, string workingDirectory)
    {
        if (IsUncPath(resolvedPath))
            return $"Access denied: UNC paths are not allowed ('{resolvedPath}').";

        if (IsDeviceFile(resolvedPath))
            return $"Access denied: device files cannot be accessed ('{resolvedPath}').";

        if (IsWithinScratch(resolvedPath))
            return null; // ephemeral scratch — see IsWithinScratch

        if (!IsWithinWorkspace(resolvedPath, workingDirectory))
            return $"Access denied: '{resolvedPath}' is outside the workspace ('{workingDirectory}').";

        return null;
    }

    /// <summary>
    /// Whether a path is inside the system temp scratch dir (e.g. /tmp on
    /// Linux/macOS, %TEMP% on Windows). The agent is allowed to use this as
    /// ephemeral scratch space — the system prompt explicitly directs test
    /// scripts and throwaway artifacts here, and background-process logs are
    /// written there. Only the temp root itself is allowed (not arbitrary
    /// paths), and the credential/device/UNC checks above still apply.
    /// </summary>
    private static bool IsWithinScratch(string resolvedPath)
    {
        var tempRoot = NormalizeDirPath(ResolveRealPath(Path.GetTempPath()));
        var normalizedPath = NormalizeDirPath(ResolveRealPath(resolvedPath));
        return normalizedPath.StartsWith(tempRoot, PathComparison);
    }

    private static bool IsWithinWorkspace(string resolvedPath, string workingDirectory)
    {
        var normalizedWorkspace = NormalizeDirPath(ResolveRealPath(workingDirectory));
        var normalizedPath      = NormalizeDirPath(ResolveRealPath(resolvedPath));

        return normalizedPath.StartsWith(normalizedWorkspace, PathComparison);
    }

    private static string ResolveRealPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);

            if (Directory.Exists(full) || File.Exists(full))
            {
                FileSystemInfo info = Directory.Exists(full)
                    ? new DirectoryInfo(full)
                    : new FileInfo(full);
                return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full;
            }

            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent) || PathComparisonEquals(parent, full))
                return full;

            return Path.Combine(ResolveRealPath(parent), Path.GetFileName(full));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Path.GetFullPath(path);
        }
    }

    private static bool PathComparisonEquals(string a, string b) =>
        string.Equals(a, b, PathComparison);

    private static bool IsProtectedFile(string resolvedPath)
    {

        foreach (var dir in ProtectedDirs)
        {
            if (resolvedPath.StartsWith(NormalizeDirPath(dir), PathComparison))
                return true;
        }

        var fileName = Path.GetFileName(resolvedPath);
        if (fileName.Equals(".env", PathComparison) ||
            fileName.StartsWith(".env.", PathComparison))
            return true;

        foreach (var name in ProtectedFileNames)
        {
            if (fileName.Equals(name, PathComparison))
                return true;
        }

        if (resolvedPath.Contains(Path.Combine(".openmono", "settings"), PathComparison))
            return true;

        // The host-owned configuration directory (settings, trust, backends, keys).
        if (resolvedPath.Contains(Path.DirectorySeparatorChar + ".openmono" + OpenMono.Config.ConfigPaths.DirSuffix + Path.DirectorySeparatorChar, PathComparison)
            || resolvedPath.EndsWith(Path.DirectorySeparatorChar + ".openmono" + OpenMono.Config.ConfigPaths.DirSuffix, PathComparison))
            return true;

        return false;
    }

    private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static bool IsDeviceFile(string resolvedPath)
    {
        if (OperatingSystem.IsWindows())
        {
            var nameWithoutExt = Path.GetFileNameWithoutExtension(resolvedPath);
            return WindowsDeviceNames.Contains(nameWithoutExt);
        }
        return resolvedPath.StartsWith("/dev/", StringComparison.Ordinal)
            || resolvedPath.StartsWith("/proc/", StringComparison.Ordinal);
    }

    private static bool IsUncPath(string resolvedPath) =>
        OperatingSystem.IsWindows() &&
        resolvedPath.StartsWith(@"\\", StringComparison.Ordinal);

    private static string NormalizeDirPath(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        + Path.DirectorySeparatorChar;
}

using System.Text.Json;
using OpenMono.Config;

namespace OpenMono.Panel;

public sealed class PanelState
{
    public int Port { get; set; } = 7475;
    public string Bind { get; set; } = "loopback";
    public string Role { get; set; } = "unknown";
    public bool WizardComplete { get; set; }
    public string? ProjectPath { get; set; }
    public string ProjectMode { get; set; } = "folder";
}

public sealed class PanelStateStore
{
    private readonly string _path;
    private readonly object _gate = new();

    public PanelStateStore(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _path = System.IO.Path.Combine(dataDirectory, "panel.json");
    }

    public string Path => _path;

    public PanelState Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path))
                return new PanelState();
            try
            {
                var json = File.ReadAllText(_path);
                return JsonSerializer.Deserialize<PanelState>(json, JsonOptions.Default) ?? new PanelState();
            }
            catch (JsonException)
            {
                return new PanelState();
            }
        }
    }

    public void Save(PanelState state)
    {
        lock (_gate)
        {
            var json = JsonSerializer.Serialize(state, JsonOptions.Indented);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
            PanelFiles.RestrictToUser(_path);
        }
    }
}

public static class PanelFiles
{
    public static void RestrictToUser(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Console.Error.WriteLine("[openmono] panel file stays in the user profile; its permissions could not be restricted: " + ex.Message);
        }
    }
}

public interface IPanelEnvironment
{
    bool IsWindows { get; }
    bool DockerAvailable { get; }
    string HomeDirectory { get; }
}

public sealed class SystemPanelEnvironment : IPanelEnvironment
{
    public bool IsWindows => OperatingSystem.IsWindows();

    public bool DockerAvailable =>
        File.Exists("/var/run/docker.sock");

    public string HomeDirectory =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}

public sealed class PanelRuntime
{
    public bool Accepting { get; private set; } = true;
    public bool LastTestOk { get; private set; }

    public void NoteTest(bool ok) => LastTestOk = ok;

    public bool TryStart(bool wizardComplete)
    {
        if (!wizardComplete)
            return false;
        Accepting = true;
        return true;
    }

    public void Stop() => Accepting = false;
}

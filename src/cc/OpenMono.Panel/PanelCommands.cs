using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenMono.Panel;

public sealed record PanelCommandSpec(string Name, string[] Args, bool Confirm, bool WindowsSupported, TimeSpan Timeout);

public static class PanelCommands
{
    public static readonly TimeSpan Short = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan Upgrade = TimeSpan.FromMinutes(15);

    public static readonly IReadOnlyDictionary<string, PanelCommandSpec> All =
        new Dictionary<string, PanelCommandSpec>(StringComparer.Ordinal)
        {
            ["start-inference"] = new("start-inference", ["start"], false, false, Short),
            ["stop-inference"] = new("stop-inference", ["stop"], true, false, Short),
            ["restart-inference"] = new("restart-inference", ["restart"], true, false, Short),
            ["upgrade-check"] = new("upgrade-check", ["upgrade", "--check"], false, false, Short),
            ["upgrade-apply"] = new("upgrade-apply", ["upgrade"], true, false, Upgrade),
            ["tunnel-start"] = new("tunnel-start", ["tunnel", "start"], false, false, Short),
            ["tunnel-stop"] = new("tunnel-stop", ["tunnel", "stop"], true, false, Short),
            ["rotate-key"] = new("rotate-key", ["tunnel", "rotate-key"], true, false, Short),
        };
}

public sealed class PanelAlreadyRunningException : Exception
{
    public PanelAlreadyRunningException()
        : base("A panel or agent is already running.")
    {
    }
}

public sealed class PanelPortExhaustedException : Exception
{
    public PanelPortExhaustedException(int from, int to)
        : base($"No free port from {from} through {to}.")
    {
    }
}

public enum PanelPortKind { Free, Agent, Busy }

public static class PanelPortChooser
{
    public static async Task<int> ChooseAsync(
        int preferred,
        Func<int, CancellationToken, Task<PanelPortKind>> probe,
        CancellationToken ct)
    {
        var last = preferred <= 7485 ? Math.Min(7485, preferred + 10) : preferred + 10;
        for (var port = preferred; port <= last; port++)
        {
            var kind = await probe(port, ct).ConfigureAwait(false);
            if (kind == PanelPortKind.Free)
                return port;
            if (kind == PanelPortKind.Agent)
                throw new PanelAlreadyRunningException();
        }
        throw new PanelPortExhaustedException(preferred, last);
    }

    public static async Task<PanelPortKind> ProbeAsync(int port, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(300));
            await tcp.ConnectAsync(IPAddress.Loopback, port, timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            return PanelPortKind.Free;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
            var json = await http.GetStringAsync($"http://127.0.0.1:{port}/api/v1/discovery", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("agent_id", out var id)
                && id.ValueKind == JsonValueKind.String
                && !string.IsNullOrEmpty(id.GetString()))
                return PanelPortKind.Agent;
        }
        catch
        {
        }
        return PanelPortKind.Busy;
    }
}

public static class PanelLogRedactor
{
    private static readonly Regex Ansi = new(@"\u001B\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled);
    private static readonly Regex Authorization = new(@"(?i)(Authorization:\s*)\S+", RegexOptions.Compiled);
    private static readonly Regex Bearer = new(@"(?i)(Bearer\s+)\S+", RegexOptions.Compiled);
    private static readonly Regex LlamaKey = new(@"(?i)(LLAMA_API_KEY=)\S+", RegexOptions.Compiled);
    private static readonly Regex ApiKey = new(@"(?i)(api_key\s*[:=]\s*)(""[^""]*""|'[^']*'|\S+)", RegexOptions.Compiled);

    public static string Redact(string? line)
    {
        if (string.IsNullOrEmpty(line))
            return "";
        line = Ansi.Replace(line, "");
        line = Authorization.Replace(line, "$1[redacted]");
        line = Bearer.Replace(line, "$1[redacted]");
        line = LlamaKey.Replace(line, "$1[redacted]");
        line = ApiKey.Replace(line, "$1[redacted]");
        return line;
    }
}

public sealed record PanelLogLine(long Seq, string Stream, string Line);

public interface IPanelChild : IDisposable
{
    StreamReader StandardOutput { get; }
    StreamReader StandardError { get; }
    Task<int> WaitForExitAsync(CancellationToken ct);
    void Kill();
}

public interface IPanelProcessFactory
{
    IPanelChild Start(ProcessStartInfo info);
}

public sealed class SystemPanelProcessFactory : IPanelProcessFactory
{
    public IPanelChild Start(ProcessStartInfo info)
    {
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        if (!process.Start())
            throw new InvalidOperationException("Could not start openmono.");
        return new SystemPanelChild(process);
    }

    private sealed class SystemPanelChild : IPanelChild
    {
        private readonly Process _process;
        public SystemPanelChild(Process process) => _process = process;
        public StreamReader StandardOutput => _process.StandardOutput;
        public StreamReader StandardError => _process.StandardError;
        public async Task<int> WaitForExitAsync(CancellationToken ct)
        {
            await _process.WaitForExitAsync(ct).ConfigureAwait(false);
            return _process.ExitCode;
        }
        public void Kill()
        {
            try { _process.Kill(entireProcessTree: true); } catch (Exception) { }
        }
        public void Dispose() => _process.Dispose();
    }
}

public sealed class PanelJob
{
    private readonly object _gate = new();
    private readonly Queue<PanelLogLine> _lines = new();
    private long _next = 1;

    public PanelJob(string id, string command)
    {
        Id = id;
        Command = command;
        State = "running";
        StartedAt = DateTime.UtcNow;
    }

    public string Id { get; }
    public string Command { get; }
    public string State { get; private set; }
    public int? ExitCode { get; private set; }
    public DateTime StartedAt { get; }
    public DateTime? FinishedAt { get; private set; }
    public string? Detail { get; private set; }
    public long LastSeq { get; private set; }
    public bool IsRunning => State == "running";

    public void AddLine(string stream, string line)
    {
        var redacted = PanelLogRedactor.Redact(line);
        lock (_gate)
        {
            var entry = new PanelLogLine(_next++, stream, redacted);
            LastSeq = entry.Seq;
            _lines.Enqueue(entry);
            while (_lines.Count > 5000)
                _lines.Dequeue();
            Monitor.PulseAll(_gate);
        }
    }

    public void Complete(int exitCode, string? detail)
    {
        lock (_gate)
        {
            if (State != "running") return;
            ExitCode = exitCode;
            Detail = detail;
            State = exitCode == 0 && detail is null ? "succeeded" : "failed";
            FinishedAt = DateTime.UtcNow;
            Monitor.PulseAll(_gate);
        }
    }

    public IReadOnlyList<PanelLogLine> ReadAfter(long after)
    {
        lock (_gate)
        {
            var list = new List<PanelLogLine>();
            foreach (var line in _lines)
            {
                if (line.Seq > after)
                    list.Add(line);
            }
            return list;
        }
    }

    public bool Wait(long after, TimeSpan timeout, CancellationToken ct)
    {
        lock (_gate)
        {
            if (LastSeq > after || State != "running")
                return true;
            using var reg = ct.Register(() =>
            {
                lock (_gate) Monitor.PulseAll(_gate);
            });
            var start = Environment.TickCount64;
            while (LastSeq <= after && State == "running" && !ct.IsCancellationRequested)
            {
                var remaining = timeout - TimeSpan.FromMilliseconds(Environment.TickCount64 - start);
                if (remaining <= TimeSpan.Zero)
                    return LastSeq > after || State != "running";
                if (!Monitor.Wait(_gate, remaining))
                    return LastSeq > after || State != "running";
            }
            return !ct.IsCancellationRequested && (LastSeq > after || State != "running");
        }
    }
}

public sealed class PanelJobTicket
{
    public required int Status { get; init; }
    public string? Error { get; init; }
    public string? Detail { get; init; }
    public string? JobId { get; init; }
    public string? Command { get; init; }
    public string? State { get; init; }
    public string? ConfirmToken { get; init; }
    public DateTime? ExpiresAt { get; init; }
    public string? BusyJobId { get; init; }
}

public sealed class PanelCommandRunner
{
    private readonly IPanelEnvironment _env;
    private readonly IPanelProcessFactory _processes;
    private readonly Func<string?> _locate;
    private readonly object _gate = new();
    private readonly Dictionary<string, PanelJob> _jobs = new();
    private PanelJob? _running;
    private string? _confirmToken;
    private string? _confirmCommand;
    private DateTime _confirmExpires;

    public TimeSpan? TimeoutOverride { get; set; }

    public PanelCommandRunner(IPanelEnvironment env, IPanelProcessFactory? processes = null, Func<string?>? locate = null)
    {
        _env = env;
        _processes = processes ?? new SystemPanelProcessFactory();
        _locate = locate ?? (() => FindCli(env.HomeDirectory, AppContext.BaseDirectory));
    }

    public bool CliPresent => _locate() is not null;

    public PanelJob? Find(string id)
    {
        lock (_gate)
            return _jobs.TryGetValue(id, out var job) ? job : null;
    }

    public PanelJobTicket Start(string? command, string? confirmToken, bool turnBusy)
    {
        if (string.IsNullOrWhiteSpace(command) || !PanelCommands.All.TryGetValue(command, out var spec))
            return Fail(400, "unknown_command");

        if (_env.IsWindows && !spec.WindowsSupported)
            return Fail(501, "not_on_windows", "The model runs on another computer.");

        lock (_gate)
        {
            if (_running is { IsRunning: true })
                return Fail(409, "job_busy", jobId: _running.Id);
        }

        if (spec.Name == "upgrade-apply" && turnBusy)
            return Fail(409, "session_busy", "A chat is running.");

        if (spec.Confirm && !ConsumeConfirm(spec.Name, confirmToken))
        {
            var token = IssueConfirm(spec.Name);
            return new PanelJobTicket
            {
                Status = 409,
                Error = "needs_confirm",
                ConfirmToken = token.Token,
                ExpiresAt = token.Expires,
                Command = spec.Name,
            };
        }

        var cli = _locate();
        if (cli is null)
            return Fail(424, "cli_missing", "OpenMono is not installed on this computer.");

        var psi = BuildStartInfo(cli, spec.Args);
        var child = _processes.Start(psi);
        var job = new PanelJob("job_" + Guid.NewGuid().ToString("N")[..8], spec.Name);
        lock (_gate)
        {
            _running = job;
            _jobs[job.Id] = job;
            while (_jobs.Count > 20)
            {
                var oldest = _jobs.Values.OrderBy(j => j.StartedAt).FirstOrDefault(j => !j.IsRunning);
                if (oldest is null) break;
                _jobs.Remove(oldest.Id);
            }
        }

        var timeout = TimeoutOverride ?? spec.Timeout;
        _ = RunJobAsync(job, child, timeout);
        return new PanelJobTicket
        {
            Status = 202,
            JobId = job.Id,
            Command = job.Command,
            State = job.State,
        };
    }

    private async Task RunJobAsync(PanelJob job, IPanelChild child, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var stdout = PumpAsync(child.StandardOutput, "stdout", job);
        var stderr = PumpAsync(child.StandardError, "stderr", job);
        try
        {
            var code = await child.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            cts.Cancel();
            await Task.WhenAll(Ignore(stdout), Ignore(stderr)).ConfigureAwait(false);
            job.Complete(code, code == 0 ? null : "The command failed.");
        }
        catch (OperationCanceledException)
        {
            child.Kill();
            await Task.WhenAll(Ignore(stdout), Ignore(stderr)).ConfigureAwait(false);
            job.Complete(-1, "timed out");
        }
        catch (Exception ex)
        {
            child.Kill();
            job.Complete(-1, ex.Message);
        }
        finally
        {
            child.Dispose();
            lock (_gate)
            {
                if (ReferenceEquals(_running, job))
                    _running = null;
            }
        }
    }

    private static async Task PumpAsync(StreamReader reader, string stream, PanelJob job)
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null) break;
                job.AddLine(stream, line);
            }
        }
        catch (Exception)
        {
        }
    }

    private static async Task Ignore(Task task)
    {
        try { await task.ConfigureAwait(false); } catch (Exception) { }
    }

    private bool ConsumeConfirm(string command, string? token)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(token) || token != _confirmToken || command != _confirmCommand)
                return false;
            if (DateTime.UtcNow > _confirmExpires)
                return false;
            _confirmToken = null;
            _confirmCommand = null;
            return true;
        }
    }

    private (string Token, DateTime Expires) IssueConfirm(string command)
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToHexString(bytes).ToLowerInvariant();
        var expires = DateTime.UtcNow.AddMinutes(2);
        lock (_gate)
        {
            _confirmToken = token;
            _confirmCommand = command;
            _confirmExpires = expires;
        }
        return (token, expires);
    }

    internal static ProcessStartInfo BuildStartInfo(string cli, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = cli,
            WorkingDirectory = Path.GetDirectoryName(cli) ?? Directory.GetCurrentDirectory(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PATH", "HOME", "USERPROFILE", "LANG" };
        foreach (var key in psi.Environment.Keys.Where(k => !keep.Contains(k)).ToArray())
            psi.Environment.Remove(key);
        psi.Environment["OPENMONO_NONINTERACTIVE"] = "1";
        return psi;
    }

    public static string? FindCli(string home, string baseDirectory)
    {
        foreach (var candidate in new[]
        {
            Path.Combine(baseDirectory, "openmono"),
            Path.Combine(home, "openmono.ai", "openmono"),
        })
        {
            if (IsShellScript(candidate))
                return candidate;
        }

        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
            return null;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, "openmono");
            if (IsShellScript(candidate))
                return candidate;
        }
        return null;
    }

    private static bool IsShellScript(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;
            using var stream = File.OpenRead(path);
            var buf = new byte[2];
            return stream.Read(buf, 0, 2) == 2 && buf[0] == (byte)'#' && buf[1] == (byte)'!';
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static PanelJobTicket Fail(int status, string error, string? detail = null, string? jobId = null) => new()
    {
        Status = status,
        Error = error,
        Detail = detail,
        BusyJobId = jobId,
        JobId = jobId,
    };
}

public static class PanelVersion
{
    public static (string Version, string Revision) Detect()
    {
        var version = "1.9.0";
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = start;
            for (var i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
            {
                var file = Path.Combine(dir, "VERSION");
                if (File.Exists(file))
                {
                    var text = File.ReadAllText(file).Trim();
                    if (text.Length > 0)
                        version = text;
                    var revision = GitRevision(dir);
                    return (version, revision);
                }
                dir = Path.GetDirectoryName(dir) ?? "";
            }
        }
        return (version, GitRevision(Directory.GetCurrentDirectory()));
    }

    private static string GitRevision(string dir)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("rev-parse");
            psi.ArgumentList.Add("--short");
            psi.ArgumentList.Add("HEAD");
            using var process = Process.Start(psi);
            if (process is null)
                return "";
            if (!process.WaitForExit(1000))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                return "";
            }
            var text = process.StandardOutput.ReadToEnd().Trim();
            return process.ExitCode == 0 ? text : "";
        }
        catch (Exception)
        {
            return "";
        }
    }
}

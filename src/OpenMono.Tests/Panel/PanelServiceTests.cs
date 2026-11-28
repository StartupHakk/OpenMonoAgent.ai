using System.Diagnostics;
using System.Text;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Panel;
using Xunit;

namespace OpenMono.Tests.Panel;

public sealed class PanelModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "openmono-panel-model-" + Guid.NewGuid().ToString("N")[..8]);

    public PanelModelTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Put_key_is_stored_and_get_does_not_return_it()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, """{"custom":"keep","llm":{"endpoint":"http://127.0.0.1:7474","model":"old"},"providers":{"openai":{"active":true,"api_key":"old-key"}}}""");
        var cfg = new AppConfig { DataDirectory = _dir };
        cfg.Llm.Endpoint = "http://127.0.0.1:7474";
        cfg.Llm.Model = "old";
        cfg.Providers["openai"] = new ProviderSettings { Active = true, ApiKey = "old-key" };

        var view = PanelModelService.Apply(cfg, new PanelModelUpdate
        {
            Source = "remote",
            Endpoint = "https://models.example/v1",
            Model = "qwen",
            ApiKey = "super-secret-key",
            ApiKeySpecified = true,
        });

        view.Source.Should().Be("remote");
        view.ApiKeySet.Should().BeTrue();
        view.Endpoint.Should().Be("https://models.example/v1");
        var again = PanelModelService.Read(cfg);
        again.ApiKeySet.Should().BeTrue();

        var saved = File.ReadAllText(path);
        saved.Should().Contain("super-secret-key");
        saved.Should().Contain("keep");
        using var doc = System.Text.Json.JsonDocument.Parse(saved);
        doc.RootElement.GetProperty("providers").GetProperty("openai").GetProperty("active").GetBoolean().Should().BeFalse();
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            (mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)).Should().Be(0);
        }

        PanelModelService.Apply(cfg, new PanelModelUpdate { Source = "remote", Model = "qwen" });
        File.ReadAllText(path).Should().Contain("super-secret-key");
    }

    [Fact]
    public void Local_source_forces_the_loopback_endpoint()
    {
        var cfg = new AppConfig { DataDirectory = _dir };
        cfg.Llm.Endpoint = "https://models.example/v1";
        var view = PanelModelService.Apply(cfg, new PanelModelUpdate { Source = "local" });
        view.Source.Should().Be("local");
        view.Endpoint.Should().Be("http://127.0.0.1:7474");
    }

    [Fact]
    public void Remote_without_an_http_address_is_rejected()
    {
        var cfg = new AppConfig { DataDirectory = _dir };
        var act = () => PanelModelService.Apply(cfg, new PanelModelUpdate { Source = "remote", Endpoint = "localhost:7474" });
        act.Should().Throw<PanelInputException>().Which.Code.Should().Be("bad_endpoint");
    }
}

public sealed class PanelProjectTests
{
    [Fact]
    public void Home_and_root_need_confirm_root()
    {
        var home = Path.Combine(Path.GetTempPath(), "openmono-panel-home-" + Guid.NewGuid().ToString("N")[..8]);
        var project = Path.Combine(home, "proj");
        Directory.CreateDirectory(project);
        try
        {
            var state = new PanelState();
            var act = () => PanelProjectService.Apply(state, home, "folder", confirmRoot: false, dockerAvailable: false, home);
            act.Should().Throw<PanelInputException>().Which.Code.Should().Be("broad_folder");

            var saved = PanelProjectService.Apply(state, home, "folder", confirmRoot: true, dockerAvailable: false, home);
            saved.Path.Should().Be(Path.GetFullPath(home));

            var projectView = PanelProjectService.Apply(state, project, "folder", confirmRoot: false, dockerAvailable: false, home);
            projectView.Path.Should().Be(Path.GetFullPath(project));

            PanelProjectService.IsBroad(Path.GetPathRoot(project)!, home).Should().BeTrue();
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Relative_missing_and_sandbox_are_rejected()
    {
        var state = new PanelState();
        var relative = () => PanelProjectService.Apply(state, "proj", "folder", false, true, "/home/me");
        relative.Should().Throw<PanelInputException>().Which.Code.Should().Be("path_not_absolute");

        var missing = Path.Combine(Path.GetTempPath(), "openmono-missing-" + Guid.NewGuid().ToString("N"));
        var gone = () => PanelProjectService.Apply(state, missing, "folder", false, true, "/home/me");
        gone.Should().Throw<PanelInputException>().Which.Code.Should().Be("not_a_folder");

        var dir = Path.Combine(Path.GetTempPath(), "openmono-sandbox-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var sandbox = () => PanelProjectService.Apply(state, dir, "sandbox", false, dockerAvailable: false, "/home/me");
            sandbox.Should().Throw<PanelInputException>().Which.Code.Should().Be("docker_required");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

public sealed class PanelCommandRunnerTests
{
    [Fact]
    public void Unknown_command_is_rejected_and_extra_args_never_reach_the_process()
    {
        var factory = new RecordingFactory();
        var env = new FakeEnv();
        var runner = new PanelCommandRunner(env, factory, () => "/opt/openmono/openmono");

        var unknown = runner.Start("reboot", null, false);
        unknown.Status.Should().Be(400);
        unknown.Error.Should().Be("unknown_command");
        factory.Last.Should().BeNull();

        var started = runner.Start("upgrade-check", null, false);
        started.Status.Should().Be(202);
        factory.Last!.ArgumentList.Should().Equal("upgrade", "--check");
        factory.Last.Environment.Should().NotContainKey("OPENMONO_HOST_BRIDGE");
        factory.Last.Environment["OPENMONO_NONINTERACTIVE"].Should().Be("1");
    }

    [Fact]
    public void Confirm_is_required_once_then_consumed()
    {
        var factory = new RecordingFactory();
        var runner = new PanelCommandRunner(new FakeEnv(), factory, () => "/opt/openmono/openmono");

        var first = runner.Start("stop-inference", null, false);
        first.Status.Should().Be(409);
        first.Error.Should().Be("needs_confirm");
        first.ConfirmToken.Should().HaveLength(64);
        factory.Last.Should().BeNull();

        var second = runner.Start("stop-inference", first.ConfirmToken, false);
        second.Status.Should().Be(202);
        factory.Last!.ArgumentList.Should().Equal("stop");

        var third = runner.Start("stop-inference", first.ConfirmToken, false);
        third.Status.Should().Be(409);
        third.Error.Should().Be("needs_confirm");
        third.ConfirmToken.Should().NotBe(first.ConfirmToken);
    }

    [Fact]
    public void Windows_rejects_model_commands()
    {
        var runner = new PanelCommandRunner(new FakeEnv { IsWindows = true }, new RecordingFactory(), () => "/opt/openmono/openmono");
        var ticket = runner.Start("start-inference", null, false);
        ticket.Status.Should().Be(501);
        ticket.Error.Should().Be("not_on_windows");
        ticket.Detail.Should().Be("The model runs on another computer.");
    }

    [Fact]
    public void Missing_cli_is_424()
    {
        var runner = new PanelCommandRunner(new FakeEnv(), new RecordingFactory(), () => null);
        var ticket = runner.Start("upgrade-check", null, false);
        ticket.Status.Should().Be(424);
        ticket.Error.Should().Be("cli_missing");
        runner.CliPresent.Should().BeFalse();
    }

    [Fact]
    public async Task Ansi_and_secrets_are_stripped_and_a_timeout_fails_the_job()
    {
        var factory = new RecordingFactory
        {
            Child = new ScriptedChild("\u001b[31mhello\u001b[0m Bearer sk-live\n", ""),
        };
        var runner = new PanelCommandRunner(new FakeEnv(), factory, () => "/opt/openmono/openmono");
        var started = runner.Start("upgrade-check", null, false);
        var job = runner.Find(started.JobId!)!;
        await WaitDone(job);
        job.State.Should().Be("succeeded");
        job.ReadAfter(0).Should().ContainSingle().Which.Line.Should().Be("hello Bearer [redacted]");

        var hanging = new ScriptedChild("", "", hang: true);
        var slow = new PanelCommandRunner(new FakeEnv(), new RecordingFactory { Child = hanging }, () => "/opt/openmono/openmono")
        {
            TimeoutOverride = TimeSpan.FromMilliseconds(200),
        };
        var ticket = slow.Start("upgrade-check", null, false);
        var timed = slow.Find(ticket.JobId!)!;
        await WaitDone(timed);
        timed.State.Should().Be("failed");
        timed.Detail.Should().Be("timed out");
        hanging.Killed.Should().BeTrue();
    }

    [Fact]
    public void Upgrade_apply_refuses_while_a_turn_is_busy()
    {
        var runner = new PanelCommandRunner(new FakeEnv(), new RecordingFactory(), () => "/opt/openmono/openmono");
        var ticket = runner.Start("upgrade-apply", null, turnBusy: true);
        ticket.Status.Should().Be(409);
        ticket.Error.Should().Be("session_busy");
    }

    [Fact]
    public void BuildStartInfo_drops_host_bridge_from_the_child_environment()
    {
        var previous = Environment.GetEnvironmentVariable("OPENMONO_HOST_BRIDGE");
        Environment.SetEnvironmentVariable("OPENMONO_HOST_BRIDGE", "1");
        try
        {
            var psi = PanelCommandRunner.BuildStartInfo("/opt/openmono/openmono", ["start"]);
            psi.Environment.ContainsKey("OPENMONO_HOST_BRIDGE").Should().BeFalse();
            psi.ArgumentList.Should().Equal("start");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_HOST_BRIDGE", previous);
        }
    }

    [Fact]
    public async Task A_taken_agent_port_refuses_to_start_and_a_busy_port_moves()
    {
        var act = () => PanelPortChooser.ChooseAsync(7475, (_, _) => Task.FromResult(PanelPortKind.Agent), CancellationToken.None);
        await act.Should().ThrowAsync<PanelAlreadyRunningException>();

        var chosen = await PanelPortChooser.ChooseAsync(
            7484,
            (port, _) => Task.FromResult(port == 7484 ? PanelPortKind.Busy : PanelPortKind.Free),
            CancellationToken.None);
        chosen.Should().Be(7485);
    }

    private static async Task WaitDone(PanelJob job)
    {
        var until = DateTime.UtcNow.AddSeconds(3);
        while (job.IsRunning && DateTime.UtcNow < until)
            await Task.Delay(20);
        job.IsRunning.Should().BeFalse();
    }

    private sealed class FakeEnv : IPanelEnvironment
    {
        public bool IsWindows { get; init; }
        public bool DockerAvailable => false;
        public string HomeDirectory => "/home/tester";
    }

    private sealed class RecordingFactory : IPanelProcessFactory
    {
        public ProcessStartInfo? Last { get; private set; }
        public ScriptedChild? Child { get; init; }

        public IPanelChild Start(ProcessStartInfo info)
        {
            Last = info;
            var child = Child ?? new ScriptedChild("", "");
            if (!child.Hang)
                child.Complete(0);
            return child;
        }
    }

    private sealed class ScriptedChild : IPanelChild
    {
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Hang { get; }
        public bool Killed { get; private set; }
        public StreamReader StandardOutput { get; }
        public StreamReader StandardError { get; }

        public ScriptedChild(string stdout, string stderr, bool hang = false)
        {
            Hang = hang;
            StandardOutput = Reader(stdout);
            StandardError = Reader(stderr);
        }

        public void Complete(int code) => _exit.TrySetResult(code);

        public Task<int> WaitForExitAsync(CancellationToken ct)
        {
            if (ct.CanBeCanceled)
                ct.Register(() => _exit.TrySetCanceled(ct));
            return Await(ct);

            async Task<int> Await(CancellationToken token)
            {
                try
                {
                    return await _exit.Task.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
            }
        }

        public void Kill()
        {
            Killed = true;
            _exit.TrySetResult(-1);
        }

        public void Dispose()
        {
        }

        private static StreamReader Reader(string text)
            => new(new MemoryStream(Encoding.UTF8.GetBytes(text)));
    }
}

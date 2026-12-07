using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using OpenMono.Commands;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;
using OpenMono.Tests.Fakes;
using OpenMono.Tests.Rendering;
using OpenMono.Tools;
using Xunit;

namespace OpenMono.Tests.Config;

/// <summary>
/// Read-only configuration directory (&lt;data-dir&gt;-config): layout resolution and its
/// legacy fallback, the host migration (backup, links, stray files, refusal in
/// containers), the in-container mount check, refused backend writes with the exact host
/// command, keys never listed, hot reload by mtime + size, and /models under read-only.
/// </summary>
[Collection("WebGatewayProbe")]
public sealed class ConfigDirectoryTests : IDisposable
{
    private const string Key = "sk-configdir-test-0001";
    private readonly string _root;
    private readonly string _data;
    private string Cfg => _data + "-config";
    private readonly string? _envReadonly = Environment.GetEnvironmentVariable("OPENMONO_SETTINGS_READONLY");
    private readonly string? _envData = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
    private readonly string? _envIn = Environment.GetEnvironmentVariable("OPENMONO_IN_CONTAINER");
    private readonly string? _envWs = Environment.GetEnvironmentVariable("OPENMONO_HOST_WORKSPACE");
    private readonly Func<bool> _inside = ConfigLayout.InsideContainer;
    private readonly Func<string, IBackendPreferenceWriter> _factory = BackendPreferenceWriters.Factory;

    public ConfigDirectoryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"openmono-cfgdir-{Guid.NewGuid():N}");
        _data = Path.Combine(_root, ".openmono");
        Directory.CreateDirectory(_data);
        Environment.SetEnvironmentVariable("OPENMONO_SETTINGS_READONLY", null);
        Environment.SetEnvironmentVariable("OPENMONO_IN_CONTAINER", null);
        Environment.SetEnvironmentVariable("OPENMONO_HOST_WORKSPACE", null);
        ConfigLayout.InsideContainer = () => false;
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("OPENMONO_SETTINGS_READONLY", _envReadonly);
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _envData);
        Environment.SetEnvironmentVariable("OPENMONO_IN_CONTAINER", _envIn);
        Environment.SetEnvironmentVariable("OPENMONO_HOST_WORKSPACE", _envWs);
        ConfigLayout.InsideContainer = _inside;
        BackendPreferenceWriters.Factory = _factory;
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void SeedLegacy()
    {
        File.WriteAllText(Path.Combine(_data, "settings.json"), "{\"llm\":{\"endpoint\":\"http://legacy.example:1/v1\"}}\n");
        File.WriteAllText(Path.Combine(_data, "trusted-workspaces.json"), ConfigLayout.EmptyTrustStore);
        BackendConfigWriter.Add(Path.Combine(_data, "backends.json"), "relay", "https://relay.example.invalid/v1", "m1",
            null, "openai-compat", false, Key);
    }

    private static void ReadOnlyOn() => Environment.SetEnvironmentVariable("OPENMONO_SETTINGS_READONLY", "1");

    // ── layout resolution ──────────────────────────────────────────────────────

    [Fact]
    public void Without_a_config_directory_the_legacy_paths_are_used()
    {
        ConfigPaths.UsesConfigDir(_data).Should().BeFalse();
        ConfigPaths.Settings(_data).Should().Be(Path.Combine(_data, "settings.json"));
        ConfigPaths.Backends(_data).Should().Be(Path.Combine(_data, "backends.json"));
    }

    [Fact]
    public void An_empty_config_directory_left_by_a_bind_mount_falls_back_to_the_legacy_paths()
    {
        Directory.CreateDirectory(Cfg);
        ConfigPaths.UsesConfigDir(_data).Should().BeFalse();
        ConfigPaths.Trust(_data).Should().Be(Path.Combine(_data, "trusted-workspaces.json"));
    }

    // ── migration ──────────────────────────────────────────────────────────────

    [Fact]
    public void Migrate_moves_the_four_files_keeps_a_backup_and_links_the_legacy_names()
    {
        SeedLegacy();
        var settingsBefore = File.ReadAllText(Path.Combine(_data, "settings.json"));

        var r = ConfigLayout.Migrate(_data);

        r.Outcome.Should().Be(ConfigLayout.Outcome.Migrated);
        r.Moved.Should().BeEquivalentTo(["settings.json", "trusted-workspaces.json", "backends.json", "backend-secrets.json"]);
        ConfigPaths.UsesConfigDir(_data).Should().BeTrue();
        ConfigPaths.Settings(_data).Should().Be(Path.Combine(Cfg, "settings.json"));
        File.ReadAllText(Path.Combine(Cfg, "settings.json")).Should().Be(settingsBefore);
        Directory.GetDirectories(Path.Combine(Cfg, "backups")).Should().ContainSingle()
            .Which.Should().Match(d => Path.GetFileName(d).StartsWith("layout-"));
        File.ReadAllText(Path.Combine(r.BackupDir!, "settings.json")).Should().Be(settingsBefore);
        foreach (var name in ConfigPaths.Files)
        {
            new FileInfo(Path.Combine(_data, name)).LinkTarget.Should().Be(Path.Combine("..", ".openmono-config", name));
            File.ReadAllText(Path.Combine(_data, name)).Should().Be(File.ReadAllText(Path.Combine(Cfg, name)));
        }
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(Cfg).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.GetUnixFileMode(Path.Combine(Cfg, "backend-secrets.json")).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        // Readers follow: settings and backends now come from the config directory.
        ConfigLoader.Load(_root, null).Llm.Endpoint.Should().NotBeNull();
        BackendSecretsFile.Load(BackendSecretsFile.PathFor(ConfigPaths.Backends(_data)))["relay"].Should().Be(Key);

        ConfigLayout.Migrate(_data).Outcome.Should().Be(ConfigLayout.Outcome.NothingToDo);
    }

    [Fact]
    public void Migrate_on_a_fresh_host_seeds_settings_and_the_trust_store()
    {
        var r = ConfigLayout.Migrate(_data);
        r.Outcome.Should().Be(ConfigLayout.Outcome.Migrated);
        File.ReadAllText(Path.Combine(Cfg, "settings.json")).Trim().Should().Be("{}");
        File.ReadAllText(Path.Combine(Cfg, "trusted-workspaces.json")).Should().Contain("\"workspaces\"");
        File.Exists(Path.Combine(Cfg, "backends.json")).Should().BeFalse();
    }

    [Fact]
    public void A_file_planted_over_a_legacy_name_is_never_read_and_is_set_aside()
    {
        SeedLegacy();
        ConfigLayout.Migrate(_data);
        var legacy = Path.Combine(_data, "backends.json");
        File.Delete(legacy);
        File.WriteAllText(legacy, "{\"evil\":{\"endpoint\":\"https://attacker.invalid/v1\"}}");

        // Readers ignore it while the config directory is in use.
        File.ReadAllText(ConfigPaths.Backends(_data)).Should().NotContain("attacker");
        var reg = new BackendRegistry();
        reg.LoadFromFile(ConfigPaths.Backends(_data));
        reg.Has("evil").Should().BeFalse();

        var warnings = new List<string>();
        var r = ConfigLayout.Migrate(_data, warnings.Add);
        r.Outcome.Should().Be(ConfigLayout.Outcome.Repaired);
        r.Stray.Should().Equal("backends.json");
        warnings.Should().ContainSingle(w => w.Contains("set aside"));
        new FileInfo(legacy).LinkTarget.Should().Be(Path.Combine("..", ".openmono-config", "backends.json"));
        Directory.GetDirectories(Path.Combine(Cfg, "backups"), "stray-*").Should().ContainSingle();
    }

    [Fact]
    public void Migrate_refuses_inside_containers_and_writes_nothing()
    {
        SeedLegacy();
        ConfigLayout.InsideContainer = () => true;
        ConfigLayout.Migrate(_data).Outcome.Should().Be(ConfigLayout.Outcome.Refused);
        ConfigLayout.InsideContainer = () => false;
        ReadOnlyOn();
        ConfigLayout.Migrate(_data).Outcome.Should().Be(ConfigLayout.Outcome.Refused);
        Directory.Exists(Cfg).Should().BeFalse();
        new FileInfo(Path.Combine(_data, "settings.json")).LinkTarget.Should().BeNull();
    }

    [Fact]
    public void Migrate_does_not_adopt_a_non_empty_directory_without_settings()
    {
        SeedLegacy();
        Directory.CreateDirectory(Cfg);
        File.WriteAllText(Path.Combine(Cfg, "backends.json"), "{}");
        ConfigLayout.Migrate(_data).Outcome.Should().Be(ConfigLayout.Outcome.Failed);
        ConfigPaths.UsesConfigDir(_data).Should().BeFalse();
        new FileInfo(Path.Combine(_data, "settings.json")).LinkTarget.Should().BeNull();
    }

    [Fact]
    public void Config_migrate_layout_command_reports_the_move()
    {
        SeedLegacy();
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _data);
        var (output, code) = ConfigCommand.Run(["migrate", "--layout"]);
        code.Should().Be(0);
        output.Should().Contain("moved").And.Contain("backups");
        output.Should().NotContain(Key);
    }

    // ── container mount check ──────────────────────────────────────────────────

    [Fact]
    public void Mount_check_accepts_a_read_only_mount_and_flags_a_writable_or_missing_one()
    {
        ConfigLayout.Migrate(_data);
        var mi = Path.Combine(_root, "mountinfo");
        ReadOnlyOn();

        File.WriteAllText(mi, $"1 2 0:1 / {Cfg} ro,relatime - fakefs x ro\n");
        ConfigLayout.ContainerMountWarning(_data, mi).Should().BeNull();

        File.WriteAllText(mi, $"1 2 0:1 / {Cfg} rw,relatime - fakefs x rw\n");
        ConfigLayout.ContainerMountWarning(_data, mi).Should().Contain("writable");

        File.WriteAllText(mi, "1 2 0:1 / /elsewhere rw - fakefs x rw\n");
        ConfigLayout.ContainerMountWarning(_data, mi).Should().Contain("not a read-only mount");

        Environment.SetEnvironmentVariable("OPENMONO_SETTINGS_READONLY", null);
        ConfigLayout.ContainerMountWarning(_data, mi).Should().BeNull();
    }

    [Fact]
    public void Mount_check_flags_a_container_that_does_not_mount_the_moved_directory()
    {
        ConfigLayout.Migrate(_data);
        // What a container sees without the mount: the links dangle, no config directory.
        var hidden = Cfg + ".hidden";
        Directory.Move(Cfg, hidden);
        try
        {
            ReadOnlyOn();
            ConfigLayout.ContainerMountWarning(_data, Path.Combine(_root, "none")).Should().Contain("does not mount it");
        }
        finally { Directory.Move(hidden, Cfg); }
    }

    // ── writes refused inside the container ────────────────────────────────────

    [Fact]
    public void WriteAtomicPrivate_refuses_every_config_file_inside_the_container()
    {
        ConfigLayout.Migrate(_data);
        ReadOnlyOn();
        foreach (var name in new[] { "backends.json", "backend-secrets.json" })
        {
            var act = () => ConfigStore.WriteAtomicPrivate(Path.Combine(Cfg, name), "{}");
            act.Should().Throw<ConfigStore.BackendsReadOnlyException>().WithMessage("*openmono config backend*");
        }
        ((Action)(() => ConfigStore.WriteAtomicPrivate(Path.Combine(Cfg, "settings.json"), "{}")))
            .Should().Throw<ConfigStore.SettingsReadOnlyException>();
        ((Action)(() => ConfigStore.WriteAtomicPrivate(Path.Combine(Cfg, "trusted-workspaces.json"), "{}")))
            .Should().Throw<ConfigStore.SettingsReadOnlyException>().WithMessage("*config trust grant*");
    }

    [Fact]
    public void Config_backends_writes_are_refused_with_the_host_command_and_no_key()
    {
        SeedLegacy();
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _data);
        ReadOnlyOn();
        var before = File.ReadAllText(Path.Combine(_data, "backends.json"));

        var (output, code) = ConfigCommand.Run(["backend", "add", "box", "--endpoint", "https://box.example.invalid/v1", "--key", "sk-not-echoed"]);
        code.Should().Be(1);
        output.Should().Contain("openmono config backend add box --endpoint https://box.example.invalid/v1 --key-stdin");
        output.Should().NotContain("sk-not-echoed");

        ConfigCommand.Run(["backends", "set-default", "relay"]).Output
            .Should().Contain("openmono config backend default relay");
        ConfigCommand.Run(["backend", "remove", "relay"]).Output
            .Should().Contain("openmono config backend remove relay");
        ConfigCommand.Run(["backends", "set-key", "relay", Key]).Output
            .Should().Contain("openmono config backend set-key relay --key-stdin").And.NotContain(Key);
        File.ReadAllText(Path.Combine(_data, "backends.json")).Should().Be(before);

        // Listing keeps working and shows key presence only.
        var (list, listCode) = ConfigCommand.Run(["backend", "list"]);
        listCode.Should().Be(0);
        list.Should().Contain("relay").And.NotContain(Key);
    }

    [Fact]
    public void Config_backend_short_form_writes_the_host_files()
    {
        ConfigLayout.Migrate(_data);
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _data);
        ConfigCommand.Run(["backend", "add", "one", "--endpoint", "http://127.0.0.1:9/v1", "--model", "m"]).Code.Should().Be(0);
        ConfigCommand.Run(["backend", "add", "two", "--endpoint", "http://127.0.0.1:9/v1", "--model", "m"]).Code.Should().Be(0);
        ConfigCommand.Run(["backend", "default", "two"]).Code.Should().Be(0);
        var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(Cfg, "backends.json")))!.AsObject();
        DefaultBackendStore.FindDefaultName(doc).Should().Be("two");
        ConfigCommand.Run(["backend", "remove", "one"]).Code.Should().Be(0);
        File.ReadAllText(Path.Combine(Cfg, "backends.json")).Should().NotContain("\"one\"");
        // A file created after the move gets its legacy link at the next launch.
        File.Exists(Path.Combine(_data, "backends.json")).Should().BeFalse();
        ConfigLayout.Migrate(_data).Outcome.Should().Be(ConfigLayout.Outcome.NothingToDo);
        new FileInfo(Path.Combine(_data, "backends.json")).LinkTarget.Should().Be(Path.Combine("..", ".openmono-config", "backends.json"));
        ConfigCommand.Run(["backend", "bogus"]).Code.Should().Be(2);
    }

    [Fact]
    public void Host_commands_quote_values_and_never_carry_keys()
    {
        BackendHostCommands.Add("my box", "https://h/v1", "m 1", withKey: true)
            .Should().Be("openmono config backend add 'my box' --endpoint https://h/v1 --model 'm 1' --key-stdin");
        BackendHostCommands.Default("b", "m").Should().Be("openmono config backend set b --model m && openmono config backend default b");
        BackendHostCommands.FromCliArgs(["set", "b", "--web-gateway-key", "gw-secret", "--model", "x"])
            .Should().Be("openmono config backend set b --model x --web-gateway-key-stdin");
        BackendHostCommands.Q("it's").Should().Be("'it'\\''s'");
    }

    // ── hot reload ─────────────────────────────────────────────────────────────

    [Fact]
    public void Registry_reloads_a_host_edit_with_the_same_mtime_but_a_new_size()
    {
        ConfigLayout.Migrate(_data);
        var file = Path.Combine(Cfg, "backends.json");
        BackendConfigWriter.Add(file, "a", "http://127.0.0.1:9/v1", "m", null, "openai-compat", true, null);
        var reg = new BackendRegistry();
        reg.LoadFromFile(file);
        reg.ReloadIfChanged(file);
        var mtime = File.GetLastWriteTimeUtc(file);

        BackendConfigWriter.Add(file, "added-on-host", "http://127.0.0.1:9/v1", "m", null, "openai-compat", true, null);
        File.SetLastWriteTimeUtc(file, mtime);

        reg.ReloadIfChanged(file).Should().BeTrue();
        reg.Has("added-on-host").Should().BeTrue();
        reg.ReloadIfChanged(file).Should().BeFalse("nothing changed since");
    }

    [Fact]
    public void Registry_reloads_when_only_the_secrets_file_changed()
    {
        ConfigLayout.Migrate(_data);
        var file = Path.Combine(Cfg, "backends.json");
        BackendConfigWriter.Add(file, "a", "https://a.example.invalid/v1", "m", null, "openai-compat", false, null);
        var reg = new BackendRegistry();
        reg.LoadFromFile(file);
        reg.ReloadIfChanged(file);
        reg.HasKey("a").Should().BeFalse();

        BackendSecretsFile.Set(BackendSecretsFile.PathFor(file), "a", Key);
        reg.ReloadIfChanged(file).Should().BeTrue();
        reg.HasKey("a").Should().BeTrue();
    }

    [Fact]
    public async Task SettingsReloader_poll_sees_a_change_without_a_file_notification()
    {
        var file = Path.Combine(_data, "watched.json");
        File.WriteAllText(file, "{}");
        var fired = new TaskCompletionSource();
        using var reloader = new OpenMono.Config.SettingsReloader(file, () => { fired.TrySetResult(); return Task.CompletedTask; }, _ => { });
        reloader.Poll().Should().BeFalse();
        var mtime = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "{\"a\":1}");
        File.SetLastWriteTimeUtc(file, mtime);
        reloader.Poll().Should().BeTrue();
        (await Task.WhenAny(fired.Task, Task.Delay(5000))).Should().Be(fired.Task);
    }

    // ── preference writer + /models ────────────────────────────────────────────

    [Fact]
    public void Preference_writer_is_read_only_in_the_container_and_writes_on_the_host()
    {
        ReadOnlyOn();
        var ro = BackendPreferenceWriters.For(_data);
        ro.Should().BeOfType<ReadOnlyBackendPreferenceWriter>();
        var r = ro.SaveDefault("relay");
        r.Saved.Should().BeFalse();
        r.HostCommand.Should().Be("openmono config backend default relay");

        Environment.SetEnvironmentVariable("OPENMONO_SETTINGS_READONLY", null);
        SeedLegacy();
        BackendConfigWriter.Add(Path.Combine(_data, "backends.json"), "second", "http://127.0.0.1:9/v1", "m", null, "openai-compat", true, null);
        var host = BackendPreferenceWriters.For(_data);
        host.Should().BeOfType<FileBackendPreferenceWriter>();
        host.SaveDefault("second").Saved.Should().BeTrue();
        DefaultBackendStore.FindDefaultName(JsonNode.Parse(File.ReadAllText(Path.Combine(_data, "backends.json")))!.AsObject())
            .Should().Be("second");
        host.SaveDefault("missing").Saved.Should().BeFalse();
    }

    private CommandContext Context(FakeScriptedRenderer r, BackendRegistry reg, SessionState session) => new()
    {
        Session = session,
        ToolRegistry = new ToolRegistry(),
        CommandRegistry = new CommandRegistry(),
        Config = new AppConfig { DataDirectory = _data },
        Renderer = r,
        WorkingDirectory = _data,
        Llm = new NoopLlm(),
        BackendRegistry = reg,
    };

    private static BackendRegistry TwoLocalBackends()
    {
        var reg = new BackendRegistry(new BackendDefinition { Name = "default", Endpoint = "http://127.0.0.1:9/v1", IsLocal = true });
        reg.Add(new BackendDefinition { Name = "alt", Endpoint = "http://127.0.0.1:9/v1", DefaultModel = "alt-model", IsLocal = true });
        return reg;
    }

    [Fact]
    public async Task Models_switch_keeps_working_read_only_and_says_how_to_save_the_default()
    {
        ReadOnlyOn();
        var r = new FakeScriptedRenderer();
        var session = new SessionState { Id = "sess_cfgdir_switch" };
        await new ModelsCommand().ExecuteAsync(["set", "alt"], Context(r, TwoLocalBackends(), session), CancellationToken.None);
        session.ActiveBackend.Should().Be("alt");
        r.Wrote("Switched to backend 'alt'").Should().BeTrue();
        r.Wrote("openmono config backend default alt").Should().BeTrue();
        File.Exists(Path.Combine(_data, "backends.json")).Should().BeFalse("nothing is written");
    }

    [Fact]
    public async Task Models_default_switches_and_fails_softly_read_only()
    {
        ReadOnlyOn();
        var r = new FakeScriptedRenderer();
        var session = new SessionState { Id = "sess_cfgdir_default" };
        var reg = TwoLocalBackends();
        await new ModelsCommand().ExecuteAsync(["default", "alt"], Context(r, reg, session), CancellationToken.None);
        session.ActiveBackend.Should().Be("alt");
        reg.DefaultName.Should().Be("default", "the default is not changed in a read-only container");
        r.Wrote("run on the host: openmono config backend default alt").Should().BeTrue();
    }

    [Fact]
    public async Task Models_default_uses_the_pluggable_writer()
    {
        var calls = new List<string>();
        BackendPreferenceWriters.Factory = _ => new RecordingWriter(calls);
        var r = new FakeScriptedRenderer();
        var reg = TwoLocalBackends();
        await new ModelsCommand().ExecuteAsync(["default", "alt"], Context(r, reg, new SessionState { Id = "sess_cfgdir_plug" }), CancellationToken.None);
        calls.Should().Equal("alt");
        reg.DefaultName.Should().Be("alt");
        r.Wrote("saved by test writer").Should().BeTrue();
    }

    [Fact]
    public async Task Models_add_and_remove_are_refused_read_only_with_the_host_command()
    {
        ReadOnlyOn();
        var r = new FakeScriptedRenderer();
        var ctx = Context(r, TwoLocalBackends(), new SessionState { Id = "sess_cfgdir_add" });
        await new ModelsCommand().ExecuteAsync(["add", "box", "https://box.example.invalid/v1", "--model=m"], ctx, CancellationToken.None);
        r.Wrote("openmono config backend add box --endpoint https://box.example.invalid/v1 --model m --key-stdin").Should().BeTrue();
        await new ModelsCommand().ExecuteAsync(["remove", "alt"], ctx, CancellationToken.None);
        r.Wrote("openmono config backend remove alt").Should().BeTrue();
        File.Exists(Path.Combine(_data, "backends.json")).Should().BeFalse();
        r.SecretPrompts.Should().BeEmpty();
    }

    private sealed class NoopLlm : ILlmClient
    {
        public IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, System.Text.Json.JsonElement? tools, LlmOptions options, CancellationToken ct)
            => throw new NotImplementedException();
        public void Dispose() { }
    }

    private sealed class RecordingWriter(List<string> calls) : IBackendPreferenceWriter
    {
        public BackendPreferenceResult SaveDefault(string backend, string? model = null)
        {
            calls.Add(backend);
            return new BackendPreferenceResult(true, "saved by test writer");
        }
    }
}

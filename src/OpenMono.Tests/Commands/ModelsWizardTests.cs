using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using OpenMono.Commands;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tests.Fakes;
using OpenMono.Tests.Rendering;
using OpenMono.Tools;
using Xunit;

namespace OpenMono.Tests.Commands;

/// <summary>
/// /models add, edit, remove and gateway: a completed wizard persists through the same
/// writer as `openmono config backends add/set` (backends.json + backend-secrets.json,
/// both owner-only); a single Ctrl+C at any step writes nothing and leaves the TUI running.
/// </summary>
public sealed class ModelsWizardTests : IDisposable
{
    private const string Key = "sk-wizard-test-0001";
    private const string NewKey = "sk-wizard-test-0002";
    private const string GwKey = "gw-wizard-test-0003";

    private readonly string _dataDir;
    private string BackendsFile => Path.Combine(_dataDir, "backends.json");
    private string SecretsFile => BackendSecretsFile.PathFor(BackendsFile);

    public ModelsWizardTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"openmono-models-wiz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    private CommandContext Context(FakeScriptedRenderer renderer, BackendRegistry registry) => new()
    {
        Session = new SessionState { Id = "sess_models_wiz" },
        ToolRegistry = new ToolRegistry(),
        CommandRegistry = new CommandRegistry(),
        Config = new AppConfig { DataDirectory = _dataDir },
        Renderer = renderer,
        WorkingDirectory = _dataDir,
        Llm = new NoopLlm(),
        BackendRegistry = registry,
    };

    private void SeedExisting()
    {
        BackendConfigWriter.Add(BackendsFile, "existing", "http://existing.example:8080/v1", "base-model",
            null, "openai-compat", false, Key);
    }

    private (byte[]? Backends, byte[]? Secrets) Snapshot() =>
        (File.Exists(BackendsFile) ? File.ReadAllBytes(BackendsFile) : null,
         File.Exists(SecretsFile) ? File.ReadAllBytes(SecretsFile) : null);

    private static JsonObject Entry(string file, string name) =>
        (JsonNode.Parse(File.ReadAllText(file)) as JsonObject)![name]!.AsObject();

    private static void AssertNoSecretsIn(FakeScriptedRenderer r, params string[] secrets)
    {
        foreach (var s in secrets)
        {
            r.Wrote(s).Should().BeFalse("keys must never reach the transcript");
            r.Questions.Should().NotContain(q => q.Contains(s));
        }
    }

    // ── add ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AddWizard_Completed_SavesThroughSharedWriter_KeyOnlyInSecretsFile()
    {
        SeedExisting();
        var registry = new BackendRegistry();
        var r = new FakeScriptedRenderer();
        // name, endpoint, model, nickname, gateway, confirm  (+ masked: key, gateway key)
        r.Enqueue("lab", "http://gpu.example:8080/v1", "lab-model", "Lab", "http://gw.example:47480", "");
        r.EnqueueSecret(Key, GwKey);

        await new ModelsCommand().ExecuteAsync(["add"], Context(r, registry), CancellationToken.None);

        var entry = Entry(BackendsFile, "lab");
        entry["endpoint"]!.GetValue<string>().Should().Be("http://gpu.example:8080/v1");
        entry["default_model"]!.GetValue<string>().Should().Be("lab-model");
        entry["nickname"]!.GetValue<string>().Should().Be("Lab");
        entry["web_gateway"]!.GetValue<string>().Should().Be("http://gw.example:47480");
        entry["is_local"]!.GetValue<bool>().Should().BeFalse();
        Entry(BackendsFile, "existing")["default_model"]!.GetValue<string>().Should().Be("base-model");

        File.ReadAllText(BackendsFile).Should().NotContain(Key).And.NotContain(GwKey);
        var secrets = BackendSecretsFile.Load(SecretsFile);
        secrets["lab"].Should().Be(Key);
        secrets[BackendSecretsFile.WebGatewayKeyName("lab")].Should().Be(GwKey);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(SecretsFile).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(BackendsFile).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        registry.Has("lab").Should().BeTrue();
        registry.GetKey("lab").Should().Be(Key);
        registry.GetWebGatewayKey("lab").Should().Be(GwKey);
        r.SecretPrompts.Should().HaveCount(2);
        AssertNoSecretsIn(r, Key, GwKey);
        r.OpenCancelScopes.Should().Be(0);
    }

    [Fact]
    public async Task AddWizard_SavedEntry_LoadsBackIntoAFreshRegistry()
    {
        var r = new FakeScriptedRenderer();
        r.Enqueue("lab", "http://gpu.example:8080/v1", "", "", "", "y");
        r.EnqueueSecret(Key);
        await new ModelsCommand().ExecuteAsync(["add"], Context(r, new BackendRegistry()), CancellationToken.None);

        var reloaded = new BackendRegistry();
        reloaded.LoadFromFile(BackendsFile);
        reloaded.Has("lab").Should().BeTrue();
        reloaded.GetKey("lab").Should().Be(Key);
        reloaded.Get("lab")!.DefaultModel.Should().BeNull();
    }

    public static TheoryData<int> AddSteps => new() { 0, 1, 2, 3, 4, 5, 6, 7 };

    // Steps: 0 name, 1 endpoint, 2 key (masked), 3 model, 4 nickname, 5 gateway,
    //        6 gateway key (masked), 7 confirm.
    [Theory]
    [MemberData(nameof(AddSteps))]
    public async Task AddWizard_CtrlCAtAnyStep_WritesNothing_AndStaysInTui(int step)
    {
        SeedExisting();
        var before = Snapshot();
        var registry = new BackendRegistry();
        var r = new FakeScriptedRenderer();

        var text = new (int Step, string Answer)[]
        {
            (0, "lab"), (1, "http://gpu.example:8080/v1"), (3, "m"), (4, "n"), (5, "http://gw.example:47480"), (7, ""),
        };
        var masked = new (int Step, string Answer)[] { (2, Key), (6, GwKey) };
        foreach (var (s, a) in text.Where(t => t.Step <= step))
            r.Enqueue(s == step ? FakeScriptedRenderer.CtrlC : a);
        foreach (var (s, a) in masked.Where(t => t.Step <= step))
            r.EnqueueSecret(s == step ? FakeScriptedRenderer.CtrlC : a);

        var act = () => new ModelsCommand().ExecuteAsync(["add"], Context(r, registry), CancellationToken.None);
        await act.Should().NotThrowAsync("Ctrl+C cancels the wizard, it does not end the app");

        Snapshot().Should().BeEquivalentTo(before, "a cancelled wizard must not write anything");
        registry.Has("lab").Should().BeFalse();
        r.Wrote("Cancelled — nothing saved.").Should().BeTrue();
        r.OpenCancelScopes.Should().Be(0);
        AssertNoSecretsIn(r, Key, GwKey);
    }

    [Fact]
    public async Task AddWizard_DeclinedConfirmation_WritesNothing()
    {
        var r = new FakeScriptedRenderer();
        r.Enqueue("lab", "http://gpu.example:8080/v1", "", "", "", "n");
        r.EnqueueSecret(Key);
        await new ModelsCommand().ExecuteAsync(["add"], Context(r, new BackendRegistry()), CancellationToken.None);

        File.Exists(BackendsFile).Should().BeFalse();
        File.Exists(SecretsFile).Should().BeFalse();
    }

    [Fact]
    public async Task AddWizard_EscOnMaskedPrompt_CancelsToo()
    {
        var r = new FakeScriptedRenderer();
        r.Enqueue("lab", "http://gpu.example:8080/v1");
        r.EnqueueSecret((string?)null);
        await new ModelsCommand().ExecuteAsync(["add"], Context(r, new BackendRegistry()), CancellationToken.None);

        File.Exists(BackendsFile).Should().BeFalse();
        r.Wrote("Cancelled — nothing saved.").Should().BeTrue();
    }

    [Fact]
    public async Task AddWizard_RejectsDuplicateAndReservedNames()
    {
        SeedExisting();
        var registry = new BackendRegistry();
        registry.LoadFromFile(BackendsFile);
        var r = new FakeScriptedRenderer();
        r.Enqueue("existing", "x" + BackendSecretsFile.WebGatewaySuffix, "has space");
        await new ModelsCommand().ExecuteAsync(["add"], Context(r, registry), CancellationToken.None);

        r.Wrote("already exists").Should().BeTrue();
        r.Wrote("must not end with").Should().BeTrue();
        r.Wrote("Cancelled — nothing saved.").Should().BeTrue("three bad names end the wizard");
        Entry(BackendsFile, "existing")["default_model"]!.GetValue<string>().Should().Be("base-model");
    }

    [Fact]
    public async Task AddOneLiner_PersistsWithMaskedKey()
    {
        var registry = new BackendRegistry();
        var r = new FakeScriptedRenderer();
        r.EnqueueSecret(Key);
        await new ModelsCommand().ExecuteAsync(["add", "lab", "http://gpu.example:8080/v1", "--model=m1"],
            Context(r, registry), CancellationToken.None);

        Entry(BackendsFile, "lab")["default_model"]!.GetValue<string>().Should().Be("m1");
        BackendSecretsFile.Load(SecretsFile)["lab"].Should().Be(Key);
        registry.GetKey("lab").Should().Be(Key);
        AssertNoSecretsIn(r, Key);
    }

    [Fact]
    public async Task AddOneLiner_CtrlCAtKeyPrompt_WritesNothing()
    {
        var registry = new BackendRegistry();
        var r = new FakeScriptedRenderer();
        r.EnqueueSecret(FakeScriptedRenderer.CtrlC);
        await new ModelsCommand().ExecuteAsync(["add", "lab", "http://gpu.example:8080/v1"],
            Context(r, registry), CancellationToken.None);

        File.Exists(BackendsFile).Should().BeFalse();
        registry.Has("lab").Should().BeFalse();
    }

    // ── edit ────────────────────────────────────────────────────────────────

    private BackendRegistry LoadedRegistry()
    {
        var registry = new BackendRegistry();
        registry.LoadFromFile(BackendsFile);
        return registry;
    }

    [Fact]
    public async Task EditWizard_Completed_UpdatesOnlyChangedFields()
    {
        SeedExisting();
        var registry = LoadedRegistry();
        var r = new FakeScriptedRenderer();
        // endpoint (keep), model, nickname, gateway (keep none), confirm  (+ masked: key)
        r.Enqueue("", "new-model", "Prod", "", "");
        r.EnqueueSecret(NewKey);

        await new ModelsCommand().ExecuteAsync(["edit", "existing"], Context(r, registry), CancellationToken.None);

        var entry = Entry(BackendsFile, "existing");
        entry["endpoint"]!.GetValue<string>().Should().Be("http://existing.example:8080/v1");
        entry["default_model"]!.GetValue<string>().Should().Be("new-model");
        entry["nickname"]!.GetValue<string>().Should().Be("Prod");
        File.ReadAllText(BackendsFile).Should().NotContain(NewKey);
        BackendSecretsFile.Load(SecretsFile)["existing"].Should().Be(NewKey);
        registry.Get("existing")!.DefaultModel.Should().Be("new-model");
        registry.GetKey("existing").Should().Be(NewKey);
        AssertNoSecretsIn(r, Key, NewKey);
        r.OpenCancelScopes.Should().Be(0);
    }

    [Fact]
    public async Task EditWizard_EnterEverywhere_IsNoChange()
    {
        SeedExisting();
        var before = Snapshot();
        var r = new FakeScriptedRenderer();
        r.Enqueue("", "", "", "");
        r.EnqueueSecret("");
        await new ModelsCommand().ExecuteAsync(["edit", "existing"], Context(r, LoadedRegistry()), CancellationToken.None);

        Snapshot().Should().BeEquivalentTo(before);
        r.Wrote("No changes").Should().BeTrue();
    }

    public static TheoryData<int> EditSteps => new() { 0, 1, 2, 3, 4, 5, 6 };

    // Steps: 0 endpoint, 1 model, 2 nickname, 3 key (masked), 4 gateway,
    //        5 gateway key (masked), 6 confirm.
    [Theory]
    [MemberData(nameof(EditSteps))]
    public async Task EditWizard_CtrlCAtAnyStep_WritesNothing(int step)
    {
        SeedExisting();
        var before = Snapshot();
        var registry = LoadedRegistry();
        var r = new FakeScriptedRenderer();

        var text = new (int Step, string Answer)[]
        {
            (0, "http://moved.example:8080/v1"), (1, "m2"), (2, "nick"), (4, "http://gw.example:47480"), (6, ""),
        };
        var masked = new (int Step, string Answer)[] { (3, NewKey), (5, GwKey) };
        foreach (var (s, a) in text.Where(t => t.Step <= step))
            r.Enqueue(s == step ? FakeScriptedRenderer.CtrlC : a);
        foreach (var (s, a) in masked.Where(t => t.Step <= step))
            r.EnqueueSecret(s == step ? FakeScriptedRenderer.CtrlC : a);

        var act = () => new ModelsCommand().ExecuteAsync(["edit", "existing"], Context(r, registry), CancellationToken.None);
        await act.Should().NotThrowAsync();

        Snapshot().Should().BeEquivalentTo(before);
        registry.Get("existing")!.DefaultModel.Should().Be("base-model");
        registry.GetKey("existing").Should().Be(Key);
        r.Wrote("Cancelled — nothing saved.").Should().BeTrue();
        r.OpenCancelScopes.Should().Be(0);
    }

    [Fact]
    public async Task EditWizard_UnsavedBackend_IsRefused()
    {
        var registry = new BackendRegistry();
        registry.Add(new BackendDefinition { Name = "envonly", Endpoint = "http://env.example:1/v1" });
        var r = new FakeScriptedRenderer();
        await new ModelsCommand().ExecuteAsync(["edit", "envonly"], Context(r, registry), CancellationToken.None);

        r.Wrote("not a saved backend").Should().BeTrue();
        File.Exists(BackendsFile).Should().BeFalse();
    }

    // ── remove / gateway ────────────────────────────────────────────────────

    [Fact]
    public async Task Remove_SavedBackend_DeletesEntryAndKeysOnDisk_ThenFromRegistry()
    {
        SeedExisting();
        BackendConfigWriter.SetWebGateway(BackendsFile, "existing", "http://gw.example:47480", GwKey);
        BackendConfigWriter.Add(BackendsFile, "other", "http://other.example:1/v1", null, null, "openai-compat", false, NewKey);
        var registry = LoadedRegistry();
        var r = new FakeScriptedRenderer();

        await new ModelsCommand().ExecuteAsync(["remove", "existing"], Context(r, registry), CancellationToken.None);

        BackendConfigWriter.Exists(BackendsFile, "existing").Should().BeFalse();
        BackendConfigWriter.Exists(BackendsFile, "other").Should().BeTrue();
        var secrets = BackendSecretsFile.Load(SecretsFile);
        secrets.Should().NotContainKey("existing");
        secrets.Should().NotContainKey(BackendSecretsFile.WebGatewayKeyName("existing"));
        secrets["other"].Should().Be(NewKey);
        registry.Has("existing").Should().BeFalse();
        LoadedRegistry().Has("existing").Should().BeFalse("the removal survives a restart");
        AssertNoSecretsIn(r, Key, GwKey, NewKey);
    }

    [Fact]
    public async Task Remove_UnsavedBackend_IsRefused_AndNothingChanges()
    {
        SeedExisting();
        var before = Snapshot();
        var registry = LoadedRegistry();
        registry.Add(new BackendDefinition { Name = "envonly", Endpoint = "http://env.example:1/v1" });
        var r = new FakeScriptedRenderer();

        await new ModelsCommand().ExecuteAsync(["remove", "envonly"], Context(r, registry), CancellationToken.None);

        r.Wrote("not a saved backend").Should().BeTrue();
        registry.Has("envonly").Should().BeTrue();
        Snapshot().Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Remove_DefaultWhileDefault_IsRefused()
    {
        BackendConfigWriter.Add(BackendsFile, "default", "http://d.example:1/v1", null, null, "openai-compat", false, Key);
        var before = Snapshot();
        var registry = LoadedRegistry();
        var r = new FakeScriptedRenderer();

        await new ModelsCommand().ExecuteAsync(["remove", "default"], Context(r, registry), CancellationToken.None);

        r.Wrote("cannot be removed while it is the default").Should().BeTrue();
        Snapshot().Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Remove_TheFlaggedDefault_WhileOthersExist_IsRefused_UntilTheDefaultMoves()
    {
        BackendConfigWriter.Add(BackendsFile, "main", "http://m.example:1/v1", null, null, "openai-compat", false, Key);
        BackendConfigWriter.Add(BackendsFile, "spare", "http://s.example:2/v1", null, null, "openai-compat", false, null);
        BackendConfigWriter.SetDefault(BackendsFile, "main");
        var before = Snapshot();
        var registry = LoadedRegistry();
        var r = new FakeScriptedRenderer();

        await new ModelsCommand().ExecuteAsync(["remove", "main"], Context(r, registry), CancellationToken.None);

        r.Wrote("is the default backend").Should().BeTrue();
        Snapshot().Should().BeEquivalentTo(before);

        BackendConfigWriter.SetDefault(BackendsFile, "spare");
        registry = LoadedRegistry();
        await new ModelsCommand().ExecuteAsync(["remove", "main"], Context(r, registry), CancellationToken.None);
        registry.Has("main").Should().BeFalse();
    }

    [Fact]
    public async Task Gateway_Set_SavesUrlAndMaskedKey_ThroughSharedWriter()
    {
        SeedExisting();
        var registry = LoadedRegistry();
        var r = new FakeScriptedRenderer();
        r.EnqueueSecret(GwKey);

        await new ModelsCommand().ExecuteAsync(["gateway", "existing", "http://gw.example:47480"],
            Context(r, registry), CancellationToken.None);

        Entry(BackendsFile, "existing")["web_gateway"]!.GetValue<string>().Should().Be("http://gw.example:47480");
        File.ReadAllText(BackendsFile).Should().NotContain(GwKey);
        BackendSecretsFile.Load(SecretsFile)[BackendSecretsFile.WebGatewayKeyName("existing")].Should().Be(GwKey);
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(SecretsFile).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        registry.Get("existing")!.WebGateway.Should().Be("http://gw.example:47480");
        registry.GetWebGatewayKey("existing").Should().Be(GwKey);
        var reloaded = LoadedRegistry();
        reloaded.Get("existing")!.WebGateway.Should().Be("http://gw.example:47480");
        reloaded.GetWebGatewayKey("existing").Should().Be(GwKey);
        AssertNoSecretsIn(r, Key, GwKey);
        r.OpenCancelScopes.Should().Be(0);
    }

    [Fact]
    public async Task Gateway_None_ClearsUrlAndKeyOnDisk()
    {
        SeedExisting();
        BackendConfigWriter.SetWebGateway(BackendsFile, "existing", "http://gw.example:47480", GwKey);
        var registry = LoadedRegistry();
        var r = new FakeScriptedRenderer();

        await new ModelsCommand().ExecuteAsync(["gateway", "existing", "none"], Context(r, registry), CancellationToken.None);

        Entry(BackendsFile, "existing").ContainsKey("web_gateway").Should().BeFalse();
        BackendSecretsFile.Load(SecretsFile).Should().NotContainKey(BackendSecretsFile.WebGatewayKeyName("existing"));
        BackendSecretsFile.Load(SecretsFile)["existing"].Should().Be(Key, "the backend key itself stays");
        registry.Get("existing")!.WebGateway.Should().BeNull();
        registry.GetWebGatewayKey("existing").Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Gateway_CtrlCOrEscAtKeyPrompt_WritesNothing(bool ctrlC)
    {
        SeedExisting();
        var before = Snapshot();
        var registry = LoadedRegistry();
        var r = new FakeScriptedRenderer();
        if (ctrlC) r.EnqueueSecret(FakeScriptedRenderer.CtrlC); else r.EnqueueSecret((string?)null);

        var act = () => new ModelsCommand().ExecuteAsync(["gateway", "existing", "http://gw.example:47480"],
            Context(r, registry), CancellationToken.None);
        await act.Should().NotThrowAsync();

        Snapshot().Should().BeEquivalentTo(before);
        registry.Get("existing")!.WebGateway.Should().BeNull();
        r.Wrote("Cancelled — nothing saved.").Should().BeTrue();
        r.OpenCancelScopes.Should().Be(0);
    }

    [Fact]
    public async Task Gateway_UnsavedBackend_IsRefused()
    {
        var registry = new BackendRegistry();
        registry.Add(new BackendDefinition { Name = "envonly", Endpoint = "http://env.example:1/v1" });
        var r = new FakeScriptedRenderer();

        await new ModelsCommand().ExecuteAsync(["gateway", "envonly", "http://gw.example:47480"],
            Context(r, registry), CancellationToken.None);

        r.Wrote("not a saved backend").Should().BeTrue();
        File.Exists(BackendsFile).Should().BeFalse();
        registry.Get("envonly")!.WebGateway.Should().BeNull();
    }

    // ── the real TUI reader ─────────────────────────────────────────────────

    // The prompt owns the terminal only once it is running (it stops the background
    // key reader first), so keys are queued after it starts.
    private static async Task<T> RunPrompt<T>(Func<T> prompt, Action queueKeys)
    {
        var task = Task.Run(prompt);
        await Task.Delay(300);
        queueKeys();
        var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        done.Should().BeSameAs(task, "the prompt must return after the scripted keys");
        return await task;
    }

    [Fact]
    public async Task TuiReader_SingleCtrlC_InsideScope_CancelsPrompts_NotTheApp()
    {
        var terminal = new TerminalMockWrapper();
        var tui = new AnsiTuiRenderer(new AppConfig { DataDirectory = _dataDir },
            new SessionState { Id = "sess_tui" }, terminal);

        using (tui.BeginCancellablePrompts())
        {
            var text = () => RunPrompt(() => tui.AskUserAsync("Backend name", CancellationToken.None).Result,
                () => terminal.QueueCtrlC());
            (await text.Should().ThrowAsync<Exception>())
                .Which.GetBaseException().Should().BeOfType<PromptCancelledException>();

            var secret = () => RunPrompt(() => tui.AskSecretAsync("API key", CancellationToken.None).Result,
                () => { terminal.QueueChar('a', ConsoleKey.A); terminal.QueueCtrlC(); });
            (await secret.Should().ThrowAsync<Exception>())
                .Which.GetBaseException().Should().BeOfType<PromptCancelledException>();
        }

        // Outside the scope a single Ctrl+C keeps its old meaning (clear the line).
        var plain = await RunPrompt(() => tui.AskUserAsync("Plain", CancellationToken.None).Result, () =>
        {
            terminal.QueueChar('x', ConsoleKey.X);
            terminal.QueueCtrlC();
            terminal.QueueChar('o', ConsoleKey.O);
            terminal.QueueChar('k', ConsoleKey.K);
            terminal.QueueEnter();
        });
        plain.Should().Be("ok");
    }

    private sealed class NoopLlm : ILlmClient
    {
        public IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? tools, LlmOptions options, CancellationToken ct)
            => throw new NotImplementedException();
        public void Dispose() { }
    }
}

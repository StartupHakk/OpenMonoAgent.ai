using FluentAssertions;
using OpenMono.Llm;
using OpenMono.Utils;

namespace OpenMono.Tests.Llm;

public class BackendRegistryTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"openmono-bkreg-{Guid.NewGuid():N}");
    // These tests write backends.json in a temp dir; the agent-container write guard
    // (ConfigStore.InAgentContainer, driven by env markers) would refuse that when the
    // suite itself runs inside a container. Markers are cleared per test and restored
    // after (same pattern as ConfigDirectoryTests).
    private readonly string? _envReadonly = Environment.GetEnvironmentVariable("OPENMONO_SETTINGS_READONLY");
    private readonly string? _envInContainer = Environment.GetEnvironmentVariable("OPENMONO_IN_CONTAINER");
    private readonly string? _envHostWorkspace = Environment.GetEnvironmentVariable("OPENMONO_HOST_WORKSPACE");

    public BackendRegistryTests()
    {
        Directory.CreateDirectory(_tempDir);
        Environment.SetEnvironmentVariable("OPENMONO_SETTINGS_READONLY", null);
        Environment.SetEnvironmentVariable("OPENMONO_IN_CONTAINER", null);
        Environment.SetEnvironmentVariable("OPENMONO_HOST_WORKSPACE", null);
    }

    [Fact]
    public void ManagedFlag_RoundTripsThroughTheFile_AndIsOmittedWhenAbsent()
    {
        var path = Path.Combine(_tempDir, "backends.json");
        var r = new BackendRegistry();
        r.Add(Def("mine", "http://127.0.0.1:7474") with { Managed = BackendDefinition.ManagedLocal });
        r.Add(Def("relay", "https://api.example"));
        r.SetDefault("mine");
        r.SaveToFile(path);

        var json = File.ReadAllText(path);
        json.Should().Contain("\"managed\": \"local\"");
        System.Text.RegularExpressions.Regex.Matches(json, "\"managed\"").Count.Should().Be(1);

        var loaded = new BackendRegistry();
        loaded.LoadFromFile(path);
        loaded.Get("mine")!.IsManagedLocal.Should().BeTrue();
        loaded.Get("relay")!.IsManagedLocal.Should().BeFalse();
    }

    [Fact]
    public void DefaultAlias_ResolvesToTheFlaggedBackend_WhenNoEntryIsNamedDefault()
    {
        var r = new BackendRegistry();
        r.Add(Def("mine", "http://127.0.0.1:7474"));
        r.Add(Def("relay", "https://api.example"));
        r.SetDefault("relay");

        r.Has("default").Should().BeTrue();
        r.Get("default")!.Name.Should().Be("relay");

        r.SetKey("default", "k1");
        r.GetKey("relay").Should().Be("k1");
        r.GetKey("default").Should().Be("k1");
        r.HasKey("mine").Should().BeFalse();

        r.SetWebGatewayKey("default", "gk");
        r.GetWebGatewayKey("relay").Should().Be("gk");
    }

    [Fact]
    public void DefaultAlias_ARealEntryNamedDefaultWins()
    {
        var r = new BackendRegistry();
        r.Add(Def("default", "http://localhost:7474"));
        r.Add(Def("relay", "https://api.example"));
        r.SetDefault("relay");

        r.Get("default")!.Endpoint.Should().Be("http://localhost:7474");
        r.SetKey("default", "own");
        r.GetKey("relay").Should().BeNull();
    }

    [Fact]
    public void DefaultAlias_IsNotCreatedWhenNothingIsConfigured()
    {
        var r = new BackendRegistry();
        r.Has("default").Should().BeFalse();
        r.Get("default").Should().BeNull();
    }

    [Fact]
    public void ResolveEndpoint_ResolvesNamedBackend()
    {
        var r = new BackendRegistry();
        r.Add(Def("default", "http://localhost:7474"));
        r.Add(Def("relay", "https://api.example"));

        r.ResolveEndpoint("relay").Should().Be("https://api.example");
        // Unknown name falls back to the registry default, not null.
        r.ResolveEndpoint("ghost").Should().Be("http://localhost:7474");
        r.ResolveEndpoint(null).Should().Be("http://localhost:7474");
    }

    [Fact]
    public void ResolveEndpoint_FallsBackToSetDefault_NotConst()
    {
        var r = new BackendRegistry();
        r.Add(Def("default", "http://localhost:7474"));
        r.Add(Def("relay", "https://api.example"));
        r.SetDefault("relay");

        // A session with no active backend must see the registry's CURRENT default,
        // not the hardcoded const — otherwise capability lookups key off the wrong
        // endpoint after a default switch.
        r.ResolveEndpoint(null).Should().Be("https://api.example");
    }

    [Fact]
    public void ResolveEndpoint_EmptyRegistry_ReturnsNull()
    {
        var r = new BackendRegistry();
        r.ResolveEndpoint("anything").Should().BeNull();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("OPENMONO_SETTINGS_READONLY", _envReadonly);
        Environment.SetEnvironmentVariable("OPENMONO_IN_CONTAINER", _envInContainer);
        Environment.SetEnvironmentVariable("OPENMONO_HOST_WORKSPACE", _envHostWorkspace);
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    private BackendDefinition Def(string name, string endpoint = "http://localhost:7474", string? model = null, bool local = true) =>
        new() { Name = name, Endpoint = endpoint, DefaultModel = model, IsLocal = local };

    [Fact]
    public void Add_Get_Has_AreCaseInsensitive()
    {
        var r = new BackendRegistry();
        r.Add(Def("default"));
        r.Has("DEFAULT").Should().BeTrue();
        r.Get("Default")?.Endpoint.Should().Be("http://localhost:7474");
        r.All.Should().HaveCount(1);
    }

    [Fact]
    public void Add_RequiresNameAndEndpoint()
    {
        var r = new BackendRegistry();
        var bad = new BackendDefinition { Name = "", Endpoint = "http://x" };
        var act = () => r.Add(bad);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Remove_AlsoDropsKey()
    {
        var r = new BackendRegistry();
        r.Add(Def("relay", local: false));
        r.SetKey("relay", "sk-1");
        r.HasKey("relay").Should().BeTrue();
        r.Remove("relay");
        r.Has("relay").Should().BeFalse();
        r.HasKey("relay").Should().BeFalse();
    }

    [Fact]
    public void Keys_ArePersisted_AndRestoredFromDisk()
    {
        var r = new BackendRegistry();
        r.Add(Def("relay", "https://api.example", model: "gpt-4o", local: false));
        r.SetKey("relay", "sk-secret");

        var path = Path.Combine(_tempDir, "backends.json");
        r.SaveToFile(path);

        var onDisk = File.ReadAllText(path);
        onDisk.Should().NotContain("sk-secret");
        onDisk.Should().NotContain("api_key");
        onDisk.Should().Contain("\"default_model\": \"gpt-4o\"");

        var secrets = File.ReadAllText(Path.Combine(_tempDir, "backend-secrets.json"));
        secrets.Should().Contain("sk-secret");

        var r2 = new BackendRegistry();
        r2.LoadFromFile(path);
        r2.Get("relay")?.DefaultModel.Should().Be("gpt-4o");
        r2.HasKey("relay").Should().BeTrue("keys are restored from the secrets file");
        r2.GetKey("relay").Should().Be("sk-secret");
        File.ReadAllText(path).Should().NotContain("api_key");
    }

    [Fact]
    public void LoadFromFile_MigratesLegacyApiKeyOutOfBackendsJson()
    {
        var path = Path.Combine(_tempDir, "backends.json");
        File.WriteAllText(path, """
        {
          "relay": {
            "endpoint": "https://api.example",
            "default_model": "gpt-4o",
            "api_key": "sk-legacy",
            "nickname": "keep-me"
          }
        }
        """);

        var r = new BackendRegistry();
        r.LoadFromFile(path);
        r.GetKey("relay").Should().Be("sk-legacy");
        r.Get("relay")!.Nickname.Should().Be("keep-me");

        var onDisk = File.ReadAllText(path);
        onDisk.Should().NotContain("sk-legacy");
        onDisk.Should().NotContain("api_key");
        onDisk.Should().Contain("keep-me");

        var secrets = File.ReadAllText(Path.Combine(_tempDir, "backend-secrets.json"));
        secrets.Should().Contain("sk-legacy");

        var r2 = new BackendRegistry();
        r2.LoadFromFile(path);
        r2.GetKey("relay").Should().Be("sk-legacy");
        File.ReadAllText(path).Should().NotContain("api_key");
    }

    [Fact]
    public void LoadFromFile_IgnoresMissingAndMalformedEntries()
    {
        var path = Path.Combine(_tempDir, "backends.json");
        File.WriteAllText(path, """
        {
          "a": { "endpoint": "http://a", "default_model": "m-a" },
          "b": "not-an-object",
          "c": { "no_endpoint": true }
        }
        """);

        var r = new BackendRegistry();
        r.LoadFromFile(path);

        r.Has("a").Should().BeTrue();
        r.Get("a")!.DefaultModel.Should().Be("m-a");
        r.Has("b").Should().BeFalse();
        r.Has("c").Should().BeFalse();
    }

    [Fact]
    public void LoadFromFile_PerservesPerEntryDefaultFlag()
    {
        var r = new BackendRegistry();
        r.Add(Def("default"));
        r.Add(Def("relay", "http://relay:10422"));
        r.SetDefault("relay");

        var path = Path.Combine(_tempDir, "flagged.json");
        r.SaveToFile(path);
        File.ReadAllText(path).Should().Contain("\"default\": true");

        var r2 = new BackendRegistry();
        r2.LoadFromFile(path);
        r2.DefaultName.Should().Be("relay");
    }

    [Fact]
    public void LoadFromFile_LegacyTopLevelDefaultStillWorks()
    {
        var path = Path.Combine(_tempDir, "legacy.json");
        File.WriteAllText(path, """
        {
          "a": { "endpoint": "http://a" },
          "b": { "endpoint": "http://b" },
          "_default_backend": "b"
        }
        """);

        var r = new BackendRegistry();
        r.LoadFromFile(path);
        r.DefaultName.Should().Be("b");
    }

    [Fact]
    public void LoopbackAlias_LeavesStoredDefsCanonical()
    {
        var r = new BackendRegistry();
        r.Add(Def("local", "http://localhost:7474"));
        r.Add(Def("127", "http://127.0.0.1:11434"));
        r.Add(Def("named", "http://llama-server:7474"));

        LoopbackAlias.Set("host.docker.internal");
        try
        {
            // Stored definitions must keep the canonical host — a SaveToFile from the
            // container must never bake host.docker.internal into a host-mounted file.
            r.Get("local")!.Endpoint.Should().Be("http://localhost:7474");
            r.Get("127")!.Endpoint.Should().Be("http://127.0.0.1:11434");
            r.Get("named")!.Endpoint.Should().Be("http://llama-server:7474");

            // The alias applies only when resolving a URL for an HTTP call.
            LoopbackAlias.Apply("http://localhost:7474/v1").Should().Be("http://host.docker.internal:7474/v1");
            LoopbackAlias.Apply("http://127.0.0.1:11434").Should().Be("http://host.docker.internal:11434");
            LoopbackAlias.Apply("http://llama-server:7474").Should().Be("http://llama-server:7474", "non-loopback hosts stay put");
            LoopbackAlias.Apply("http://host.docker.internal:7474").Should().Be("http://host.docker.internal:7474", "already-aliased is idempotent");
        }
        finally
        {
            LoopbackAlias.Set(null);
        }
    }

    [Fact]
    public void LoadFromFile_MissingFile_IsNoOp()
    {
        var r = new BackendRegistry();
        r.LoadFromFile(Path.Combine(_tempDir, "does-not-exist.json"));
        r.All.Should().BeEmpty();
        r.RegistryError.Should().BeNull();
    }

    [Fact]
    public void LoadFromFile_CorruptJson_SetsRegistryError_AndKeepsOnlySeededEntries()
    {
        var path = Path.Combine(_tempDir, "backends.json");
        // Trailing comma — strictly invalid JSON; the loader must NOT forgive it.
        File.WriteAllText(path, """{ "a": { "endpoint": "http://a", }, }""");

        var r = new BackendRegistry();
        r.Add(Def("seeded", "http://seeded")); // in-memory seed survives
        r.LoadFromFile(path);

        r.RegistryError.Should().NotBeNull();
        r.RegistryError!.Should().Contain(path);
        r.All.Select(d => d.Name).Should().ContainSingle().Which.Should().Be("seeded");
    }

    [Fact]
    public void LoadFromFile_ValidAfterCorrupt_ClearsRegistryError()
    {
        var path = Path.Combine(_tempDir, "backends.json");
        File.WriteAllText(path, "{ broken");
        var r = new BackendRegistry();
        r.LoadFromFile(path);
        r.RegistryError.Should().NotBeNull();

        File.WriteAllText(path, """{ "ok": { "endpoint": "http://ok" } }""");
        r.LoadFromFile(path);

        r.RegistryError.Should().BeNull();
        r.Get("ok").Should().NotBeNull();
    }

    [Fact]
    public void ReloadIfChanged_CorruptEdit_SetsRegistryError_WithoutWipingMemory()
    {
        var path = Path.Combine(_tempDir, "backends.json");
        var r = new BackendRegistry();
        r.Add(Def("one", "http://one"));
        r.SaveToFile(path);
        r.RegistryError.Should().BeNull();

        // Simulate a hand-edit that left a trailing comma (strictly invalid JSON);
        // the mtime/size change triggers a reload that must fail loudly, not silently.
        File.WriteAllText(path, """{ "one": { "endpoint": "http://one", }, }""");
        r.ReloadIfChanged(path);

        r.RegistryError.Should().NotBeNull();
        r.RegistryError!.Should().Contain(path);
        r.Get("one").Should().NotBeNull(); // last in-memory entry untouched, no stale copy served
    }

    [Fact]
    public void SaveToFile_WritesReadableDefinitionsOnly()
    {
        var r = new BackendRegistry();
        r.Add(Def("default", model: "qwen"));
        var path = Path.Combine(_tempDir, "backends.json");
        r.SaveToFile(path);
        File.Exists(path).Should().BeTrue();
    }

    [Fact]
    public void ContextSize_RoundTripsThroughBackendsJson()
    {
        var r = new BackendRegistry();
        r.Add(Def("sized") with { ContextSize = 32_768 });
        r.Add(Def("plain"));
        var path = Path.Combine(_tempDir, "backends-ctx.json");
        r.SaveToFile(path);

        File.ReadAllText(path).Should().Contain("\"context_size\": 32768");

        var loaded = new BackendRegistry();
        loaded.LoadFromFile(path);
        loaded.Get("sized")!.ContextSize.Should().Be(32_768);
        loaded.Get("plain")!.ContextSize.Should().BeNull();
    }

    [Fact]
    public void SaveToFile_IsOwnerOnlyAndLeavesNoTempFile()
    {
        var r = new BackendRegistry();
        r.Add(Def("default", model: "qwen"));
        var path = Path.Combine(_tempDir, "backends.json");
        r.SaveToFile(path);

        // backends.json and backend-secrets.json both go through the owner-only
        // atomic path and never leave a leftover temp file.
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            mode.HasFlag(UnixFileMode.GroupRead).Should().BeFalse();
            mode.HasFlag(UnixFileMode.OtherRead).Should().BeFalse();
        }
        // WriteAtomicPrivate temps are ".<name>.tmp-<guid>" — "*.tmp" would
        // miss a leftover; "*.tmp*" catches both shapes.
        Directory.GetFiles(_tempDir, "*.tmp*").Should().BeEmpty();
    }
}

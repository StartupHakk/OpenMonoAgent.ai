using FluentAssertions;
using OpenMono.Llm;
using OpenMono.Utils;

namespace OpenMono.Tests.Llm;

public class BackendRegistryTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"openmono-bkreg-{Guid.NewGuid():N}");

    public BackendRegistryTests() => Directory.CreateDirectory(_tempDir);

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
        onDisk.Should().Contain("sk-secret", "keys are now persisted alongside backend defs");
        onDisk.Should().Contain("\"default_model\": \"gpt-4o\"");

        var r2 = new BackendRegistry();
        r2.LoadFromFile(path);
        r2.Get("relay")?.DefaultModel.Should().Be("gpt-4o");
        r2.HasKey("relay").Should().BeTrue("keys are restored from disk");
        r2.GetKey("relay").Should().Be("sk-secret");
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
    public void SaveToFile_IsOwnerOnlyAndLeavesNoTempFile()
    {
        var r = new BackendRegistry();
        r.Add(Def("default", model: "qwen"));
        var path = Path.Combine(_tempDir, "backends.json");
        r.SaveToFile(path);

        // AUDIT #11: backends.json can hold API keys — it must go through the
        // same owner-only atomic path as settings.json and never leave a
        // leftover temp file (the old fixed "backends.json.tmp" could hold a
        // key world-readable after a crash mid-write).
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

    [Fact]
    public void SaveToFile_OmitsEphemeralAcpKeys()
    {
        var r = new BackendRegistry();
        r.Add(Def("remote", "https://api.example", local: false));
        r.SetKey("remote", "secret-from-acp", persist: false);
        r.SetKey("default", "kept-cli-key", persist: true);
        r.Add(Def("default"));
        var path = Path.Combine(_tempDir, "backends.json");
        r.SaveToFile(path);
        var text = File.ReadAllText(path);
        text.Should().NotContain("secret-from-acp");
        text.Should().Contain("kept-cli-key");
    }
}

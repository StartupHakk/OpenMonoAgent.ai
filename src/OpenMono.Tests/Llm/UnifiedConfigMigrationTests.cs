using System.Text.Json.Nodes;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;

namespace OpenMono.Tests.Llm;

public sealed class UnifiedConfigMigrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"openmono-ucm-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string?> _env = [];

    public UnifiedConfigMigrationTests()
    {
        Directory.CreateDirectory(_dir);
        foreach (var n in new[] { "OPENMONO_DATA_DIR", "OPENMONO_ENDPOINT", "OPENMONO_MODEL", "OPENMONO_API_KEY", "OPENMONO_CONTEXT_SIZE" })
        {
            _env[n] = Environment.GetEnvironmentVariable(n);
            Environment.SetEnvironmentVariable(n, null);
        }
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _dir);
    }

    public void Dispose()
    {
        foreach (var (k, v) in _env) Environment.SetEnvironmentVariable(k, v);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string P(string f) => Path.Combine(_dir, f);
    private void W(string f, string json) => File.WriteAllText(P(f), json);
    private JsonObject Backends() => (JsonObject)JsonNode.Parse(File.ReadAllText(P("backends.json")))!;
    private JsonObject Settings() => (JsonObject)JsonNode.Parse(File.ReadAllText(P("settings.json")))!;
    private Dictionary<string, string> Secrets() => BackendSecretsFile.Load(P("backend-secrets.json"));
    private string Snapshot() => string.Join("\n", new[] { "backends.json", "backend-secrets.json", "settings.json" }
        .Select(f => File.Exists(P(f)) ? File.ReadAllText(P(f)) : "(absent)"));

    private const string SeededLocal = """
        { "default": { "name": "default", "endpoint": "http://127.0.0.1:7474", "default_model": "m-local", "is_local": true },
          "local":   { "name": "local",   "endpoint": "http://127.0.0.1:7474/", "is_local": true } }
        """;

    [Fact]
    public void SeededDefault_PointingAtAnExistingBackend_IsMerged_KeyMoves_AndItBecomesTheDefault()
    {
        W("backends.json", SeededLocal);
        W("backend-secrets.json", """{ "default": "server-key", "default@web_gateway": "gw-key" }""");
        W("settings.json", """{ "llm": { "endpoint": "http://127.0.0.1:7474", "model": "m-local" } }""");

        var r = UnifiedConfigMigration.Run(_dir);

        r.Outcome.Should().Be(UnifiedConfigMigration.Outcome.Migrated);
        var b = Backends();
        b.ContainsKey("default").Should().BeFalse();
        b["local"]!["default"]!.GetValue<bool>().Should().BeTrue();
        b["local"]!["default_model"]!.GetValue<string>().Should().Be("m-local", "fields the seeded entry had move over");
        Secrets()["local"].Should().Be("server-key");
        Secrets()["local@web_gateway"].Should().Be("gw-key");
        Secrets()["default"].Should().Be("server-key", "legacy mirror for older images");
        Secrets().Should().NotContainKey("default@web_gateway");
    }

    [Fact]
    public void SecondRun_IsANoOp_AndMakesNoBackup()
    {
        W("backends.json", SeededLocal);
        W("backend-secrets.json", """{ "default": "k" }""");
        UnifiedConfigMigration.Run(_dir).Outcome.Should().Be(UnifiedConfigMigration.Outcome.Migrated);
        var after = Snapshot();
        var backups = Directory.GetDirectories(P("backups")).Length;

        UnifiedConfigMigration.Run(_dir).Outcome.Should().Be(UnifiedConfigMigration.Outcome.NothingToDo);

        Snapshot().Should().Be(after);
        Directory.GetDirectories(P("backups")).Length.Should().Be(backups);
    }

    [Fact]
    public void SeededRemoteDefault_IsRenamedByPort_IsLocalIsRecomputed_AndStaysTheDefault()
    {
        W("backends.json", """{ "default": { "name": "default", "endpoint": "http://relay.example:10070", "is_local": true } }""");
        W("backend-secrets.json", """{ "default": "relay-key" }""");

        UnifiedConfigMigration.Run(_dir).Outcome.Should().Be(UnifiedConfigMigration.Outcome.Migrated);

        var b = Backends();
        b.ContainsKey("default").Should().BeFalse();
        b["relay-10070"]!["is_local"]!.GetValue<bool>().Should().BeFalse("the seeded entry was always marked local");
        b["relay-10070"]!["default"]!.GetValue<bool>().Should().BeTrue();
        Secrets()["relay-10070"].Should().Be("relay-key");
    }

    [Fact]
    public void SeededDefault_ThatIsNotTheDefault_IsKeptAsAnOrdinaryBackend()
    {
        W("backends.json", """
            { "default": { "name": "default", "endpoint": "http://old.example:1" },
              "relay":   { "name": "relay",   "endpoint": "http://relay.example:2", "default": true }, "_default_backend": "relay" }
            """);

        UnifiedConfigMigration.Run(_dir);

        var b = Backends();
        b.ContainsKey("default").Should().BeFalse();
        b["relay-1"]!["endpoint"]!.GetValue<string>().Should().Be("http://old.example:1", "an endpoint is never dropped");
        (b["relay-1"]!["default"] is null || !b["relay-1"]!["default"]!.GetValue<bool>()).Should().BeTrue();
        b["relay"]!["default"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public void SettingsOnlyInstall_GetsItsDefaultBackend_WithModelAndKey()
    {
        W("settings.json", """{ "llm": { "endpoint": "http://127.0.0.1:7474", "model": "m1" } }""");
        W("backend-secrets.json", """{ "default": "k1" }""");

        UnifiedConfigMigration.Run(_dir);

        var e = Backends()["local"]!;
        e["endpoint"]!.GetValue<string>().Should().Be("http://127.0.0.1:7474");
        e["default_model"]!.GetValue<string>().Should().Be("m1");
        e["default"]!.GetValue<bool>().Should().BeTrue();
        Secrets()["local"].Should().Be("k1");
    }

    [Fact]
    public void GlobalContextCap_BecomesPerBackendCap_ExceptWhenItIsTheBuiltInDefault()
    {
        W("backends.json", """{ "a": { "endpoint": "http://a.example:1", "default": true }, "b": { "endpoint": "http://b.example:2", "context_size": 4096 } }""");
        W("settings.json", """{ "llm": { "context_size": 65536 } }""");

        UnifiedConfigMigration.Run(_dir);

        Backends()["a"]!["context_size"]!.GetValue<int>().Should().Be(65536);
        Backends()["b"]!["context_size"]!.GetValue<int>().Should().Be(4096, "an existing cap is never overwritten");
        Settings()["llm"]!["context_size"]!.GetValue<int>().Should().Be(65536, "settings.json keeps it for older images");

        W("backends.json", """{ "a": { "endpoint": "http://a.example:1", "default": true } }""");
        W("settings.json", $$"""{ "llm": { "context_size": {{new LlmConfig().ContextSize}} } }""");
        UnifiedConfigMigration.Run(_dir).Outcome.Should().Be(UnifiedConfigMigration.Outcome.NothingToDo);
    }

    [Fact]
    public void DryRun_WritesNothing_AndRollback_RestoresEveryFile()
    {
        W("backends.json", SeededLocal);
        W("backend-secrets.json", """{ "default": "k" }""");
        var before = Snapshot();

        var dry = UnifiedConfigMigration.Run(_dir, dryRun: true);
        dry.Outcome.Should().Be(UnifiedConfigMigration.Outcome.DryRun);
        dry.Journal.Should().NotBeEmpty();
        Snapshot().Should().Be(before);
        Directory.Exists(P("backups")).Should().BeFalse();

        UnifiedConfigMigration.Run(_dir).Outcome.Should().Be(UnifiedConfigMigration.Outcome.Migrated);
        File.Exists(P("settings.json")).Should().BeTrue("the mirror created it");

        UnifiedConfigMigration.Rollback(_dir).Outcome.Should().Be(UnifiedConfigMigration.Outcome.RolledBack);

        Snapshot().Should().Be(before);
        File.Exists(P("settings.json")).Should().BeFalse("it did not exist before the migration");
    }

    [Fact]
    public void WhenSettingsAndTheFlaggedDefaultDisagree_TheDefaultWins_AndTheJournalSaysSo()
    {
        W("settings.json", """{ "llm": { "endpoint": "http://relay.example:1", "model": "x" } }""");
        W("backends.json", """
            { "relay": { "name": "relay", "endpoint": "http://relay.example:1" },
              "mine":  { "name": "mine",  "endpoint": "http://127.0.0.1:7474", "default_model": "mm", "default": true } }
            """);

        var r = UnifiedConfigMigration.Run(_dir);

        r.Journal.Should().Contain(j => j.Contains("'mine'") && j.Contains("'relay'") && j.Contains("precedence"));
        Settings()["llm"]!["endpoint"]!.GetValue<string>().Should().Be("http://127.0.0.1:7474");
        ConfigLoader.Load(_dir).Llm.Endpoint.Should().Be("http://127.0.0.1:7474");
        UnifiedConfigMigration.Run(_dir).Outcome.Should().Be(UnifiedConfigMigration.Outcome.NothingToDo);
    }

    [Fact]
    public void TheLoopbackBackendOnTheInferencePort_IsFlaggedManaged_OnlyOne_AndOnlyOnce()
    {
        W("settings.json", """{ "inference": { "port": 7474 } }""");
        W("backends.json", """
            { "mine":  { "name": "mine",  "endpoint": "http://127.0.0.1:7474", "default": true },
              "other": { "name": "other", "endpoint": "http://127.0.0.1:9000" },
              "relay": { "name": "relay", "endpoint": "http://relay.example:7474" } }
            """);

        UnifiedConfigMigration.Run(_dir).Outcome.Should().Be(UnifiedConfigMigration.Outcome.Migrated);

        var b = Backends();
        b["mine"]!["managed"]!.GetValue<string>().Should().Be("local");
        b["other"]!.AsObject().ContainsKey("managed").Should().BeFalse();
        b["relay"]!.AsObject().ContainsKey("managed").Should().BeFalse("only a loopback endpoint can be this machine's server");
        UnifiedConfigMigration.Run(_dir).Outcome.Should().Be(UnifiedConfigMigration.Outcome.NothingToDo);
    }

    [Fact]
    public void Journal_NamesBackends_ButNeverKeysOrEndpoints()
    {
        W("backends.json", """{ "default": { "name": "default", "endpoint": "http://very-private-host.example:4242" } }""");
        W("backend-secrets.json", """{ "default": "sk-topsecret-value" }""");

        var r = UnifiedConfigMigration.Run(_dir);

        var journal = string.Join("\n", r.Journal) + File.ReadAllText(Path.Combine(r.BackupDir!, "journal.txt"));
        journal.Should().NotContain("sk-topsecret-value").And.NotContain("very-private-host");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(Path.Combine(r.BackupDir!, "backend-secrets.json"))
                .Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(r.BackupDir!)
                .Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void UnreadableSecrets_MeansNothingIsTouched()
    {
        W("backends.json", SeededLocal);
        W("backend-secrets.json", "{ not json");
        var before = Snapshot();

        UnifiedConfigMigration.Run(_dir).Outcome.Should().Be(UnifiedConfigMigration.Outcome.Failed);

        Snapshot().Should().Be(before);
    }

    [Fact]
    public void EffectiveSettings_AreTheSameBeforeAndAfter_ForALegacyInstall()
    {
        W("settings.json", """{ "llm": { "endpoint": "http://relay.example:10070", "model": "big", "context_size": 65536 } }""");
        W("backends.json", """{ "default": { "name": "default", "endpoint": "http://relay.example:10070", "default_model": "big", "is_local": true } }""");
        W("backend-secrets.json", """{ "default": "k-relay" }""");

        var before = ConfigLoader.Load(_dir);
        UnifiedConfigMigration.Run(_dir).Outcome.Should().Be(UnifiedConfigMigration.Outcome.Migrated);
        var after = ConfigLoader.Load(_dir);

        after.Llm.Endpoint.Should().Be(before.Llm.Endpoint);
        after.Llm.Model.Should().Be(before.Llm.Model);
        after.Llm.ApiKey.Should().Be(before.Llm.ApiKey);
        after.Llm.ContextSize.Should().Be(before.Llm.ContextSize);
        after.Llm.ContextSizeExplicit.Should().Be(before.Llm.ContextSizeExplicit);
    }
}

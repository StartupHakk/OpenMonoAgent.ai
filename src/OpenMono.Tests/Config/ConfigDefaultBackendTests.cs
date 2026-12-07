using System.Text.Json.Nodes;
using FluentAssertions;
using OpenMono.Commands;
using OpenMono.Llm;

namespace OpenMono.Tests.Config;

/// <summary>
/// `openmono config set llm.*` edits the default backend (backends.json / backend-secrets.json)
/// through the same path as `config backends set`; settings.json only mirrors endpoint and model.
/// </summary>
public sealed class ConfigDefaultBackendTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"openmono-cfg-db-{Guid.NewGuid():N}");
    private readonly string? _saved = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");

    public ConfigDefaultBackendTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _dir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _saved);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string P(string name) => Path.Combine(_dir, name);
    private JsonObject Backends() => (JsonObject)JsonNode.Parse(File.ReadAllText(P("backends.json")))!;
    private JsonObject Settings() => (JsonObject)JsonNode.Parse(File.ReadAllText(P("settings.json")))!;
    private Dictionary<string, string> Secrets() => BackendSecretsFile.Load(P("backend-secrets.json"));
    private (string Output, int Code) Run(params string[] a) => ConfigCommand.Run(a);

    [Fact]
    public void SetEndpoint_OnEmptyInstall_CreatesAFlaggedLocalBackend_NotOneNamedDefault()
    {
        var (output, code) = Run("set", "llm.endpoint", "http://127.0.0.1:7474");

        code.Should().Be(0, output);
        var b = Backends();
        b.ContainsKey("default").Should().BeFalse();
        b["local"]!["endpoint"]!.GetValue<string>().Should().Be("http://127.0.0.1:7474");
        b["local"]!["is_local"]!.GetValue<bool>().Should().BeTrue();
        b["local"]!["default"]!.GetValue<bool>().Should().BeTrue();
        Settings()["llm"]!["endpoint"]!.GetValue<string>().Should().Be("http://127.0.0.1:7474", "compat mirror");
        Run("get", "llm.endpoint").Output.Should().Be("llm.endpoint = http://127.0.0.1:7474");
    }

    [Fact]
    public void SetEndpoint_Remote_CreatesRelayNamedByPort()
    {
        Run("set", "llm.endpoint", "http://relay.example:10070").Code.Should().Be(0);

        var b = Backends();
        b["relay-10070"]!["is_local"]!.GetValue<bool>().Should().BeFalse();
        b["relay-10070"]!["default"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public void SetLlmFields_EditTheExistingDefault_AndNeverLeakTheKey()
    {
        Run("backends", "add", "mine", "--endpoint", "http://127.0.0.1:7474", "--local", "true");
        Run("backends", "add", "relay", "--endpoint", "http://relay.example:1", "--default").Code.Should().Be(0);

        Run("set", "llm.model", "big-model").Code.Should().Be(0);
        Run("set", "llm.context_size", "65536").Code.Should().Be(0);
        var (output, code) = Run("set", "llm.api_key", "sk-very-secret");

        code.Should().Be(0);
        output.Should().NotContain("sk-very-secret");
        var b = Backends();
        b["relay"]!["default_model"]!.GetValue<string>().Should().Be("big-model");
        b["relay"]!["context_size"]!.GetValue<int>().Should().Be(65536);
        b["mine"]!.AsObject().ContainsKey("default_model").Should().BeFalse("only the default backend changes");
        File.ReadAllText(P("backends.json")).Should().NotContain("sk-very-secret");
        Secrets()["relay"].Should().Be("sk-very-secret");
        Secrets().Should().NotContainKey("mine");
        Secrets()["default"].Should().Be("sk-very-secret", "legacy mirror for older agent images");
        File.ReadAllText(P("settings.json")).Should().NotContain("sk-very-secret");
        Settings()["llm"]!["model"]!.GetValue<string>().Should().Be("big-model");
        Run("get", "llm.api_key").Output.Should().Be("llm.api_key = (masked)");
        Run("get", "llm.context_size").Output.Should().Be("llm.context_size = 65536");

        Run("set", "llm.context_size", "0").Code.Should().Be(0);
        Backends()["relay"]!.AsObject().ContainsKey("context_size").Should().BeFalse();
    }

    [Fact]
    public void SetEndpoint_Invalid_IsRejected_WithoutWriting()
    {
        Run("set", "llm.endpoint", "not a url").Code.Should().Be(2);
        Run("set", "llm.context_size", "lots").Code.Should().Be(2);
        File.Exists(P("backends.json")).Should().BeFalse();
    }

    [Fact]
    public void AddingABackend_DoesNotReplaceTheDefaultThatSettingsDescribed()
    {
        File.WriteAllText(P("settings.json"), """{ "llm": { "endpoint": "http://old.example:9", "model": "m" } }""");

        Run("backends", "add", "relay", "--endpoint", "http://relay.example:1").Code.Should().Be(0);

        var b = Backends();
        b["relay-9"]!["endpoint"]!.GetValue<string>().Should().Be("http://old.example:9");
        b["relay-9"]!["default"]!.GetValue<bool>().Should().BeTrue();
        (b["relay"]!["default"] is null || !b["relay"]!["default"]!.GetValue<bool>()).Should().BeTrue();
        OpenMono.Config.DefaultBackendOverlay.Read(_dir)!.Endpoint.Should().Be("http://old.example:9");
    }

    [Fact]
    public void FirstBackendBecomesDefault_AndALaterOneDoesNotTakeOver()
    {
        Run("backends", "add", "a", "--endpoint", "http://a.example:1").Code.Should().Be(0);
        Run("backends", "add", "b", "--endpoint", "http://b.example:2").Code.Should().Be(0);

        OpenMono.Config.DefaultBackendOverlay.Read(_dir)!.Name.Should().Be("a");
    }

    [Fact]
    public void SetDefault_MovesTheMirror()
    {
        Run("backends", "add", "a", "--endpoint", "http://a.example:1", "--key", "ka");
        Run("backends", "add", "b", "--endpoint", "http://b.example:2", "--key", "kb");

        Run("backends", "set-default", "b").Code.Should().Be(0);

        Settings()["llm"]!["endpoint"]!.GetValue<string>().Should().Be("http://b.example:2");
        Secrets()["default"].Should().Be("kb");
    }

    [Fact]
    public void RemovingTheDefault_WhileOthersExist_IsRefused()
    {
        Run("backends", "add", "a", "--endpoint", "http://a.example:1");
        Run("backends", "add", "b", "--endpoint", "http://b.example:2");

        var (output, code) = Run("backends", "remove", "a");

        code.Should().Be(1);
        output.Should().Contain("set-default");
        Backends().ContainsKey("a").Should().BeTrue();
    }

    [Fact]
    public void EnsureManaged_IsIdempotent_DoesNotRotateTheKey_AndLeavesARelayDefaultAlone()
    {
        Run("backends", "add", "relay", "--endpoint", "http://relay.example:1", "--key", "relay-key");
        var keyFile = P("server.key");
        File.WriteAllText(keyFile, "server-key\n");

        var args = new[] { "backends", "ensure-managed", "--endpoint", "http://127.0.0.1:7474",
                           "--model", "m", "--context-size", "32768", "--key-file", keyFile };
        Run(args).Code.Should().Be(0);
        Run(args).Code.Should().Be(0);

        var b = Backends();
        b["local"]!["managed"]!.GetValue<string>().Should().Be("local");
        b["local"]!["context_size"]!.GetValue<int>().Should().Be(32768);
        Secrets()["local"].Should().Be("server-key");
        OpenMono.Config.DefaultBackendOverlay.Read(_dir)!.Name.Should().Be("relay", "auto never takes the default from a relay");

        // Without a key argument an existing key is left as it is.
        Run("backends", "ensure-managed", "--endpoint", "http://127.0.0.1:7474").Code.Should().Be(0);
        Secrets()["local"].Should().Be("server-key");
    }

    [Fact]
    public void EnsureManaged_OnFreshInstall_BecomesTheDefault_AndRefusesToAdoptARemoteBackendNamedLocal()
    {
        Run("backends", "ensure-managed", "--endpoint", "http://127.0.0.1:7474").Code.Should().Be(0);
        OpenMono.Config.DefaultBackendOverlay.Read(_dir)!.Name.Should().Be("local");

        Run("backends", "add", "local", "--endpoint", "http://elsewhere.example:5");
        var (output, code) = Run("backends", "ensure-managed", "--endpoint", "http://127.0.0.1:7474");
        code.Should().Be(1);
        output.Should().Contain("not a local server");
    }

    [Fact]
    public void EndpointMovedOffTheMachine_EndsManagedStatus()
    {
        Run("backends", "ensure-managed", "--endpoint", "http://127.0.0.1:7474").Code.Should().Be(0);

        Run("set", "llm.endpoint", "http://relay.example:1").Code.Should().Be(0);

        Backends()["local"]!.AsObject().ContainsKey("managed").Should().BeFalse();
        Backends()["local"]!["is_local"]!.GetValue<bool>().Should().BeFalse();
    }
}

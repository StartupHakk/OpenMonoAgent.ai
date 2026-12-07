using FluentAssertions;
using OpenMono.Commands;

namespace OpenMono.Tests.Config;

/// <summary>
/// #6: `openmono config get` must never crash on a config that holds secrets
/// and never print them — whole-file dump, targeted key, or parent subtree.
/// </summary>
public sealed class ConfigCommandTests : IDisposable
{
    private readonly string _dataDir;
    private readonly string? _savedDataDir;

    private const string WithSecrets = """
        {
          "llm": { "endpoint": "http://localhost:7474/v1", "api_key": "sk-topsecret", "model": "qwen" },
          "web": { "brave_api_key": "brave-tok", "enabled": true }
        }
        """;

    public ConfigCommandTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"openmono-config-cmd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
        _savedDataDir = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _dataDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _savedDataDir);
        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    private void Settings(string json) =>
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), json);

    [Fact]
    public void Get_WholeFile_WithSecrets_MasksInsteadOfThrowing()
    {
        Settings(WithSecrets);

        var (output, code) = ConfigCommand.Run(["get"]);

        code.Should().Be(0);
        output.Should().Contain("(masked)");
        output.Should().NotContain("sk-topsecret").And.NotContain("brave-tok");
    }

    [Fact]
    public void Get_WholeFile_BareKeyLeafExclusion_IsCaseInsensitive()
    {
        // Bare "key"/"keys" leaves are deliberately NOT secrets (IsSecretName
        // exclusion) — but the check ran before ToLowerInvariant, so "KEY"
        // was masked while "key" was not. Case must not change the rule.
        Settings("""{ "misc": { "key": "sort-field", "KEY": "sort-field-2" } }""");

        var (output, code) = ConfigCommand.Run(["get"]);

        code.Should().Be(0);
        output.Should().NotContain("(masked)");
        output.Should().Contain("sort-field").And.Contain("sort-field-2");
    }

    [Fact]
    public void Get_NestedSecretKey_IsMasked()
    {
        Settings(WithSecrets);

        var (output, code) = ConfigCommand.Run(["get", "web.brave_api_key"]);

        code.Should().Be(0);
        output.Should().Be("web.brave_api_key = (masked)");
    }

    [Fact]
    public void Get_ParentObject_MasksNestedSecrets()
    {
        Settings(WithSecrets);

        var (output, code) = ConfigCommand.Run(["get", "llm"]);

        code.Should().Be(0);
        output.Should().Contain("(masked)");
        output.Should().NotContain("sk-topsecret");
        output.Should().Contain("http://localhost:7474/v1");
    }

    [Fact]
    public void Get_NonSecretKey_StillPrints()
    {
        Settings(WithSecrets);

        var (output, code) = ConfigCommand.Run(["get", "llm.endpoint"]);

        code.Should().Be(0);
        output.Should().Be("http://localhost:7474/v1");
    }

    [Fact]
    public void Set_SecretKey_EchoMasksValue()
    {
        Settings(WithSecrets);

        var (output, code) = ConfigCommand.Run(["set", "web.brave_api_key", "brand-new-tok"]);

        code.Should().Be(0);
        output.Should().NotContain("brand-new-tok");
        File.ReadAllText(Path.Combine(_dataDir, "settings.json")).Should().Contain("brand-new-tok");
    }

    [Fact]
    public void Set_DefaultApiKey_GoesToSecretsFile_NotSettings()
    {
        Settings(WithSecrets);

        var (output, code) = ConfigCommand.Run(["set", "llm.api_key", "sk-brand-new"]);

        code.Should().Be(0);
        output.Should().NotContain("sk-brand-new");
        var settings = File.ReadAllText(Path.Combine(_dataDir, "settings.json"));
        settings.Should().NotContain("sk-brand-new").And.NotContain("sk-topsecret");
        System.Text.Json.Nodes.JsonNode.Parse(settings)!["llm"]!.AsObject().ContainsKey("api_key").Should().BeFalse();
        settings.Should().Contain("http://localhost:7474/v1");
        File.ReadAllText(Path.Combine(_dataDir, "backend-secrets.json")).Should().Contain("sk-brand-new");
        ConfigCommand.Run(["get", "llm.api_key"]).Output.Should().Be("llm.api_key = (masked)");
    }

    [Fact]
    public void Set_WebGatewayKey_GoesToSecretsFile_AsGlobalGatewayEntry()
    {
        Settings(WithSecrets);

        var (output, code) = ConfigCommand.Run(["set", "web.gateway_key", "gw-tok"]);

        code.Should().Be(0);
        output.Should().NotContain("gw-tok");
        File.ReadAllText(Path.Combine(_dataDir, "settings.json")).Should().NotContain("gw-tok");
        OpenMono.Llm.BackendSecretsFile.Load(Path.Combine(_dataDir, "backend-secrets.json"))["@web_gateway"]
            .Should().Be("gw-tok");
        ConfigCommand.Run(["get", "web.gateway_key"]).Output.Should().Be("web.gateway_key = (masked)");
    }

    [Fact]
    public void Get_TrailingDotKey_StillMasked()
    {
        Settings(WithSecrets);

        // TryResolve strips empty segments, so 'llm.api_key.' resolves the
        // secret — IsSecretPath must parse the key the same way.
        var (output, code) = ConfigCommand.Run(["get", "llm.api_key."]);

        code.Should().Be(0);
        output.Should().NotContain("sk-topsecret");
    }

    [Fact]
    public void Set_JsonObjectWithSecret_EchoMasksNestedSecret()
    {
        Settings(WithSecrets);

        var (output, code) = ConfigCommand.Run(["set", "git", """{"token":"gh-pat-abc","name":"mono"}"""]);

        code.Should().Be(0);
        output.Should().NotContain("gh-pat-abc");
        // The file itself keeps the real value; only the echo is masked.
        File.ReadAllText(Path.Combine(_dataDir, "settings.json")).Should().Contain("gh-pat-abc");
    }

    [Fact]
    public void BackendsSetKey_WritesSecretsFile_NotBackendsJson()
    {
        var backends = Path.Combine(_dataDir, "backends.json");
        File.WriteAllText(backends, """
        {
          "relay": { "name": "relay", "endpoint": "https://example.invalid", "provider_type": "openai-compat", "is_local": false, "api_key": "sk-old" }
        }
        """);

        var (output, code) = ConfigCommand.Run(["backends", "set-key", "relay", "sk-from-config"]);

        code.Should().Be(0);
        output.Should().NotContain("sk-from-config");
        var onDisk = File.ReadAllText(backends);
        onDisk.Should().NotContain("sk-from-config").And.NotContain("sk-old").And.NotContain("api_key");
        File.ReadAllText(Path.Combine(_dataDir, "backend-secrets.json")).Should().Contain("sk-from-config");
    }

    private string BackendsFile => Path.Combine(_dataDir, "backends.json");
    private string SecretsFile => Path.Combine(_dataDir, "backend-secrets.json");

    [Fact]
    public void BackendsAdd_WithWebGateway_StoresUrlInBackends_AndKeyOnlyInSecrets()
    {
        var (output, code) = ConfigCommand.Run(["backends", "add", "relay", "--endpoint", "https://example.invalid/v1",
            "--key", "sk-model", "--web-gateway", "https://gw.example.invalid/", "--web-gateway-key", "gw-secret"]);

        code.Should().Be(0, output);
        output.Should().NotContain("gw-secret").And.NotContain("sk-model");
        var defs = File.ReadAllText(BackendsFile);
        defs.Should().Contain("\"web_gateway\": \"https://gw.example.invalid\"")
            .And.NotContain("gw-secret").And.NotContain("sk-model");
        var secrets = OpenMono.Llm.BackendSecretsFile.Load(SecretsFile);
        secrets["relay@web_gateway"].Should().Be("gw-secret");
        secrets["relay"].Should().Be("sk-model");

        var (list, _) = ConfigCommand.Run(["backends", "list"]);
        list.Should().Contain("web_gateway=https://gw.example.invalid").And.Contain("gateway key=set")
            .And.NotContain("gw-secret").And.NotContain("sk-model");
    }

    [Fact]
    public void BackendsSet_EditsGateway_ClearsIt_AndRemoveDropsTheGatewayKey()
    {
        ConfigCommand.Run(["backends", "add", "relay", "--endpoint", "https://example.invalid/v1"]).Code.Should().Be(0);

        var (o1, c1) = ConfigCommand.Run(["backends", "set", "relay", "--web-gateway", "http://gw.example.invalid:8080",
            "--web-gateway-key", "gw-1", "--model", "m1"]);
        c1.Should().Be(0, o1);
        o1.Should().NotContain("gw-1");
        File.ReadAllText(BackendsFile).Should().Contain("http://gw.example.invalid:8080").And.Contain("\"m1\"").And.NotContain("gw-1");
        OpenMono.Llm.BackendSecretsFile.Load(SecretsFile)["relay@web_gateway"].Should().Be("gw-1");

        ConfigCommand.Run(["backends", "set", "relay", "--web-gateway", "none"]).Code.Should().Be(0);
        File.ReadAllText(BackendsFile).Should().NotContain("web_gateway");
        // Clearing the URL alone keeps a stored key (explicit --web-gateway-key "" clears it).
        OpenMono.Llm.BackendSecretsFile.Load(SecretsFile).Should().ContainKey("relay@web_gateway");

        ConfigCommand.Run(["backends", "remove", "relay"]).Code.Should().Be(0);
        OpenMono.Llm.BackendSecretsFile.Load(SecretsFile).Should().NotContainKey("relay@web_gateway").And.NotContainKey("relay");
    }

    [Theory]
    [InlineData("add", "x", "--endpoint", "https://e.invalid", "--web-gateway", "ftp://nope")]
    [InlineData("add", "x@web_gateway", "--endpoint", "https://e.invalid")]
    [InlineData("set", "missing", "--web-gateway", "https://gw.invalid")]
    public void Backends_RejectsBadGatewayInput(params string[] args)
    {
        var (_, code) = ConfigCommand.Run(["backends", .. args]);
        code.Should().NotBe(0);
    }
}

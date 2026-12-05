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
}

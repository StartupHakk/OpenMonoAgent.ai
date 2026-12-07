using FluentAssertions;
using OpenMono.Commands;
using OpenMono.Llm;

namespace OpenMono.Tests.Config;

/// <summary>
/// `--key-stdin` / `--key-file` keep a key off the command line. They used to be documented but
/// not parsed, so `config set llm.api_key --key-stdin` stored the literal text "--key-stdin".
/// </summary>
public sealed class ConfigKeyInputTests : IDisposable
{
    private const string Key = "k-0123456789abcdef";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"openmono-cfg-key-{Guid.NewGuid():N}");
    private readonly string? _saved = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");

    public ConfigKeyInputTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _dir);
    }

    public void Dispose()
    {
        ConfigKeyInput.StdinOverride = null;
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _saved);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private Dictionary<string, string> Secrets() => BackendSecretsFile.Load(Path.Combine(_dir, "backend-secrets.json"));
    private static (string Output, int Code) Run(params string[] a) => ConfigCommand.Run(a);
    private void Stdin(string text) => ConfigKeyInput.StdinOverride = new StringReader(text);

    [Fact]
    public void SetLlmApiKey_KeyStdin_StoresTheKeyNotTheFlag()
    {
        Stdin(Key + "\n");
        var (output, code) = Run("set", "llm.api_key", "--key-stdin");

        code.Should().Be(0, output);
        output.Should().NotContain(Key);
        Secrets().Values.Should().Contain(Key).And.NotContain("--key-stdin");
    }

    [Fact]
    public void SetLlmApiKey_KeyFile_ReadsTheFirstLine()
    {
        var f = Path.Combine(_dir, "k.txt");
        File.WriteAllText(f, Key + "\nignored\n");

        Run("set", "llm.api_key", "--key-file", f).Code.Should().Be(0);

        Secrets().Values.Should().Contain(Key);
    }

    [Fact]
    public void SetLlmApiKey_UnknownKeyFlag_IsRefusedNotStored()
    {
        var (output, code) = Run("set", "llm.api_key", "--key-stdn");

        code.Should().Be(2);
        output.Should().Contain("usage");
        File.Exists(Path.Combine(_dir, "backend-secrets.json")).Should().BeFalse();
    }

    [Fact]
    public void SetLlmApiKey_EmptyStdin_IsAnErrorNotAnEmptyKey()
    {
        Stdin("\n");
        var (output, code) = Run("set", "llm.api_key", "--key-stdin");

        code.Should().Be(2);
        output.Should().Contain("no key");
        File.Exists(Path.Combine(_dir, "backend-secrets.json")).Should().BeFalse();
    }

    [Fact]
    public void SetGatewayKey_KeyStdin_Works()
    {
        Stdin(Key);
        Run("set", "web.gateway_key", "--key-stdin").Code.Should().Be(0);
        Secrets().Values.Should().Contain(Key);
    }

    [Fact]
    public void BackendsAdd_KeyStdin_AndWebGatewayKeyFile()
    {
        var gw = Path.Combine(_dir, "gw.key");
        File.WriteAllText(gw, "gw-secret\n");
        Stdin(Key);

        var (output, code) = Run("backends", "add", "relay", "--endpoint", "https://relay.example.com/v1",
            "--key-stdin", "--web-gateway", "https://gw.example.com", "--web-gateway-key-file", gw);

        code.Should().Be(0, output);
        var s = Secrets();
        s["relay"].Should().Be(Key);
        s["relay@web_gateway"].Should().Be("gw-secret");
    }

    [Fact]
    public void BackendsAdd_KeyFile_Works()
    {
        var f = Path.Combine(_dir, "k.txt");
        File.WriteAllText(f, Key);
        Run("backends", "add", "relay", "--endpoint", "https://relay.example.com/v1", "--key-file", f).Code.Should().Be(0);
        Secrets()["relay"].Should().Be(Key);
    }

    [Fact]
    public void BackendsSetKey_KeyStdin_AndKeyFile()
    {
        Run("backends", "add", "relay", "--endpoint", "https://relay.example.com/v1").Code.Should().Be(0);

        Stdin(Key);
        Run("backends", "set-key", "relay", "--key-stdin").Code.Should().Be(0);
        Secrets()["relay"].Should().Be(Key);

        var f = Path.Combine(_dir, "k2.txt");
        File.WriteAllText(f, "second-key");
        Run("backends", "set-key", "relay", "--key-file", f).Code.Should().Be(0);
        Secrets()["relay"].Should().Be("second-key");
    }

    [Fact]
    public void BackendsSet_KeyStdin_Works()
    {
        Run("backends", "add", "relay", "--endpoint", "https://relay.example.com/v1").Code.Should().Be(0);
        Stdin(Key);
        Run("backends", "set", "relay", "--key-stdin").Code.Should().Be(0);
        Secrets()["relay"].Should().Be(Key);
    }

    [Fact]
    public void BackendsSetKey_UnknownKeyFlag_IsRefusedNotStored()
    {
        Run("backends", "add", "relay", "--endpoint", "https://relay.example.com/v1").Code.Should().Be(0);
        var (_, code) = Run("backends", "set-key", "relay", "--key-stdn");

        code.Should().Be(2);
        Secrets().Should().NotContainKey("relay");
    }

    [Fact]
    public void TwoStdinKeysInOneCommand_AreRefused()
    {
        Stdin(Key);
        var (output, code) = Run("backends", "add", "relay", "--endpoint", "https://relay.example.com/v1",
            "--key-stdin", "--web-gateway", "https://gw.example.com", "--web-gateway-key-stdin");

        code.Should().Be(2);
        output.Should().Contain("only one key");
    }

    [Fact]
    public void MissingKeyFile_IsAnError()
    {
        var (output, code) = Run("set", "llm.api_key", "--key-file", Path.Combine(_dir, "nope"));
        code.Should().Be(2);
        output.Should().Contain("error");
    }
}

using FluentAssertions;
using OpenMono.Config;

namespace OpenMono.Tests.Config;

/// <summary>
/// The default backend in backends.json (+ its key in backend-secrets.json) is the source of
/// truth for the default model's endpoint, model, context cap and key.
/// </summary>
public sealed class DefaultBackendOverlayTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"openmono-overlay-{Guid.NewGuid():N}");
    private readonly string _data;
    private readonly Dictionary<string, string?> _env = [];

    public DefaultBackendOverlayTests()
    {
        _data = Path.Combine(_root, "data");
        Directory.CreateDirectory(_data);
        foreach (var name in new[]
        {
            "OPENMONO_ENDPOINT", "OPENMONO_MODEL", "OPENMONO_API_KEY", "OPENMONO_CONTEXT_SIZE",
            "OPENMONO_WORKSPACE", "OPENMONO_DATA_DIR", "OPENMONO_WEB_GATEWAY",
        })
        {
            _env[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _data);
    }

    public void Dispose()
    {
        foreach (var (k, v) in _env) Environment.SetEnvironmentVariable(k, v);
        try { Directory.Delete(_root, true); } catch { }
    }

    private void File_(string name, string json) => File.WriteAllText(Path.Combine(_data, name), json);

    private AppConfig Load() => ConfigLoader.Load(_root);

    [Fact]
    public void DefaultBackend_OverridesLegacySettingsValues()
    {
        File_("settings.json", """{ "llm": { "endpoint": "http://stale.test:1", "model": "stale-model" } }""");
        File_("backends.json", """
            { "relay": { "endpoint": "http://relay.test:10070", "default_model": "relay-model", "context_size": 65536, "default": true },
              "mine":  { "endpoint": "http://127.0.0.1:7474", "managed": "local" } }
            """);
        File_("backend-secrets.json", """{ "relay": "relay-key", "mine": "mine-key" }""");

        var config = Load();

        config.Llm.Endpoint.Should().Be("http://relay.test:10070");
        config.Llm.Model.Should().Be("relay-model");
        config.Llm.ApiKey.Should().Be("relay-key");
        config.Llm.ContextSize.Should().Be(65536);
        config.Llm.ContextSizeExplicit.Should().BeFalse(
            "a backend's context_size is a fallback for when its server reports nothing, " +
            "not a cap — the server's own answer wins");
    }

    [Fact]
    public void LegacyDefaultPointer_AndSingleEntry_AreHonored()
    {
        File_("backends.json", """
            { "a": { "endpoint": "http://a.test:1" }, "b": { "endpoint": "http://b.test:2" }, "_default_backend": "b" }
            """);
        Load().Llm.Endpoint.Should().Be("http://b.test:2");

        File_("backends.json", """{ "only": { "endpoint": "http://only.test:3" } }""");
        Load().Llm.Endpoint.Should().Be("http://only.test:3");
    }

    [Fact]
    public void NoDefaultBackend_LeavesSettingsValuesAlone()
    {
        File_("settings.json", """{ "llm": { "endpoint": "http://settings.test:1", "model": "m" } }""");
        // Two entries, none flagged, no pointer: there is no default to project.
        File_("backends.json", """{ "a": { "endpoint": "http://a.test:1" }, "b": { "endpoint": "http://b.test:2" } }""");

        var config = Load();

        config.Llm.Endpoint.Should().Be("http://settings.test:1");
        config.Llm.Model.Should().Be("m");
    }

    [Fact]
    public void EnvironmentOverrides_StillWinOverTheDefaultBackend()
    {
        File_("backends.json", """{ "relay": { "endpoint": "http://relay.test:1", "default": true } }""");
        Environment.SetEnvironmentVariable("OPENMONO_ENDPOINT", "http://env.test:9");
        Environment.SetEnvironmentVariable("OPENMONO_MODEL", "env-model");

        var config = Load();

        config.Llm.Endpoint.Should().Be("http://env.test:9");
        config.Llm.Model.Should().Be("env-model");
    }

    [Fact]
    public void KeyFallsBackToTheLegacyDefaultSecret_WhenTheBackendHasNone()
    {
        File_("backends.json", """{ "relay": { "endpoint": "http://relay.test:1", "default": true } }""");
        File_("backend-secrets.json", """{ "default": "legacy-key" }""");

        Load().Llm.ApiKey.Should().Be("legacy-key");
    }

    [Fact]
    public void UnreadableBackendsFile_IsIgnored()
    {
        File_("settings.json", """{ "llm": { "endpoint": "http://settings.test:1" } }""");
        File_("backends.json", "{ not json");

        Load().Llm.Endpoint.Should().Be("http://settings.test:1");
    }
}

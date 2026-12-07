using FluentAssertions;
using OpenMono.Commands;
using OpenMono.Llm;

namespace OpenMono.Tests.Llm;

public sealed class BackendSecretsFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"openmono-secrets-{Guid.NewGuid():N}");
    private readonly string _backends;
    private readonly string _secrets;

    public BackendSecretsFileTests()
    {
        Directory.CreateDirectory(_dir);
        _backends = Path.Combine(_dir, "backends.json");
        _secrets = Path.Combine(_dir, BackendSecretsFile.FileName);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void WriteBackends(string json) => File.WriteAllText(_backends, json);

    private const string OneBackend = """
        { "relay": { "name": "relay", "endpoint": "https://relay.example/v1" } }
        """;

    private BackendRegistry Load()
    {
        var r = new BackendRegistry();
        r.LoadFromFile(_backends);
        return r;
    }

    [Fact]
    public void Corrupt_secrets_file_is_never_overwritten()
    {
        WriteBackends(OneBackend);
        const string corrupt = "{ \"relay\": \"k1\", ";
        File.WriteAllText(_secrets, corrupt);

        var r = Load();
        r.Has("relay").Should().BeTrue("backends still load");
        r.HasKey("relay").Should().BeFalse();

        r.SetKey("relay", "k2");
        var save = () => r.SaveToFile(_backends);
        save.Should().Throw<BackendSecretsUnreadableException>();

        File.ReadAllText(_secrets).Should().Be(corrupt);
        File.ReadAllText(_secrets + BackendSecretsFile.BackupSuffix).Should().Be(corrupt);
        var set = () => BackendSecretsFile.Set(_secrets, "relay", "k3");
        set.Should().Throw<BackendSecretsUnreadableException>();
        File.ReadAllText(_secrets).Should().Be(corrupt);
    }

    [Fact]
    public void Non_object_secrets_file_counts_as_unreadable()
    {
        File.WriteAllText(_secrets, "[\"k\"]");
        BackendSecretsFile.TryLoad(_secrets, out var keys).Should().BeFalse();
        keys.Should().BeEmpty();
    }

    [Fact]
    public void Missing_secrets_file_is_an_empty_successful_read()
    {
        BackendSecretsFile.TryLoad(_secrets, out var keys).Should().BeTrue();
        keys.Should().BeEmpty();
    }

    [Fact]
    public void Save_keeps_entries_the_registry_did_not_load()
    {
        WriteBackends(OneBackend);
        File.WriteAllText(_secrets, """{ "relay": "k1", "elsewhere": "k-other" }""");

        var r = Load();
        r.GetKey("relay").Should().Be("k1");
        r.SetKey("relay", "k2");
        r.SaveToFile(_backends);

        var keys = BackendSecretsFile.Load(_secrets);
        keys["relay"].Should().Be("k2");
        keys["elsewhere"].Should().Be("k-other");
    }

    [Fact]
    public void RemoveKey_clears_memory_and_deletes_only_that_entry_on_save()
    {
        WriteBackends(OneBackend);
        File.WriteAllText(_secrets, """{ "relay": "k1", "elsewhere": "k-other" }""");

        var r = Load();
        r.RemoveKey("relay");
        r.HasKey("relay").Should().BeFalse();
        r.SaveToFile(_backends);

        var keys = BackendSecretsFile.Load(_secrets);
        keys.Should().NotContainKey("relay");
        keys["elsewhere"].Should().Be("k-other");
    }

    [Fact]
    public void Secrets_file_wins_over_a_legacy_api_key()
    {
        WriteBackends("""{ "relay": { "name": "relay", "endpoint": "https://relay.example/v1", "api_key": "k-legacy" } }""");
        File.WriteAllText(_secrets, """{ "relay": "k-current" }""");

        var r = Load();

        r.GetKey("relay").Should().Be("k-current");
        BackendSecretsFile.Load(_secrets)["relay"].Should().Be("k-current");
        File.ReadAllText(_backends).Should().NotContain("api_key");
    }

    [Fact]
    public void Legacy_api_key_moves_to_the_secrets_file()
    {
        WriteBackends("""{ "relay": { "name": "relay", "endpoint": "https://relay.example/v1", "api_key": "k-legacy" } }""");

        var r = Load();

        r.GetKey("relay").Should().Be("k-legacy");
        BackendSecretsFile.Load(_secrets)["relay"].Should().Be("k-legacy");
        File.ReadAllText(_backends).Should().NotContain("api_key");
    }

    [Fact]
    public void Legacy_api_key_stays_put_when_the_secrets_file_is_unreadable()
    {
        WriteBackends("""{ "relay": { "name": "relay", "endpoint": "https://relay.example/v1", "api_key": "k-legacy" } }""");
        File.WriteAllText(_secrets, "not json");

        var r = Load();

        r.GetKey("relay").Should().Be("k-legacy", "the key still works in memory");
        File.ReadAllText(_backends).Should().Contain("api_key", "nothing is stripped while the key has nowhere safe to go");
        File.ReadAllText(_secrets).Should().Be("not json");
    }

    [Fact]
    public void Reload_clears_a_key_that_was_removed_from_the_file()
    {
        WriteBackends(OneBackend);
        File.WriteAllText(_secrets, """{ "relay": "k1" }""");
        var r = Load();
        r.Add(new BackendDefinition { Name = "seeded", Endpoint = "http://localhost:1" });
        r.SetKey("seeded", "k-memory");
        r.ReloadIfChanged(_backends); // records the current mtimes

        BackendSecretsFile.Set(_secrets, "relay", null);
        File.SetLastWriteTimeUtc(_secrets, DateTime.UtcNow.AddSeconds(5));
        r.ReloadIfChanged(_backends);

        r.HasKey("relay").Should().BeFalse("a key removed on disk is removed in memory too");
        r.GetKey("seeded").Should().Be("k-memory", "keys that never came from the file are untouched");
    }

    [Fact]
    public void Writes_are_owner_only_and_leave_no_temp_files()
    {
        BackendSecretsFile.Set(_secrets, "relay", "k1");
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(_secrets);
            mode.Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        Directory.GetFiles(_dir, "*.tmp*").Should().BeEmpty();
    }

    [Fact]
    public void ConfigCommand_set_key_refuses_an_unreadable_secrets_file()
    {
        var saved = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _dir);
        try
        {
            WriteBackends("""{ "relay": { "name": "relay", "endpoint": "https://relay.example/v1", "api_key": "k-legacy" } }""");
            File.WriteAllText(_secrets, "not json");

            var (output, code) = ConfigCommand.Run(["backends", "set-key", "relay", "k-new"]);

            code.Should().Be(1);
            output.Should().Contain("could not be read").And.NotContain("k-new");
            File.ReadAllText(_secrets).Should().Be("not json");
            File.ReadAllText(_backends).Should().Contain("k-legacy", "the legacy key is not stripped when it cannot be stored");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", saved);
        }
    }
}

using System.Text.Json.Nodes;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;

namespace OpenMono.Tests.Llm;

public sealed class DefaultKeyMigrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"openmono-dkm-{Guid.NewGuid():N}");
    private string Settings => Path.Combine(_dir, "settings.json");
    private string Secrets => Path.Combine(_dir, BackendSecretsFile.FileName);

    public DefaultKeyMigrationTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Moves_key_backs_up_and_is_idempotent()
    {
        File.WriteAllText(Settings, """{"llm":{"endpoint":"http://x:1","api_key":"k-one","model":"m"},"web":{"gateway":"http://g:2"}}""");

        DefaultKeyMigration.Run(_dir).Should().Be(DefaultKeyMigration.Outcome.Migrated);

        BackendSecretsFile.Load(Secrets)["default"].Should().Be("k-one");
        var settings = JsonNode.Parse(File.ReadAllText(Settings))!;
        settings["llm"]!.AsObject().ContainsKey("api_key").Should().BeFalse();
        settings["llm"]!["model"]!.GetValue<string>().Should().Be("m");
        settings["web"]!["gateway"]!.GetValue<string>().Should().Be("http://g:2");
        File.ReadAllText(Settings).Should().NotContain("k-one");

        var backups = Directory.GetFiles(_dir, "settings.json.bak-*-pre-key-migration");
        backups.Should().ContainSingle();
        var backupText = File.ReadAllText(backups[0]);
        backupText.Should().NotContain("k-one");
        backupText.Should().Contain("http://x:1").And.Contain("http://g:2");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(backups[0]).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(Secrets).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(Settings).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        DefaultKeyMigration.Run(_dir).Should().Be(DefaultKeyMigration.Outcome.NothingToDo);
        Directory.GetFiles(_dir, "settings.json.bak-*").Should().ContainSingle();
    }

    [Fact]
    public void Different_key_already_in_secrets_is_a_conflict_and_changes_nothing()
    {
        File.WriteAllText(Settings, """{"llm":{"api_key":"k-settings"}}""");
        BackendSecretsFile.Set(Secrets, "default", "k-secrets");
        string? warning = null;

        DefaultKeyMigration.Run(_dir, w => warning = w).Should().Be(DefaultKeyMigration.Outcome.Conflict);

        File.ReadAllText(Settings).Should().Contain("k-settings");
        BackendSecretsFile.Load(Secrets)["default"].Should().Be("k-secrets");
        warning.Should().NotBeNull();
        warning.Should().NotContain("k-settings").And.NotContain("k-secrets");
        Directory.GetFiles(_dir, "settings.json.bak-*").Should().BeEmpty();
    }

    [Fact]
    public void Same_key_in_both_strips_the_settings_copy()
    {
        File.WriteAllText(Settings, """{"llm":{"api_key":"same"}}""");
        BackendSecretsFile.Set(Secrets, "default", "same");
        BackendSecretsFile.Set(Secrets, "relay", "r");

        DefaultKeyMigration.Run(_dir).Should().Be(DefaultKeyMigration.Outcome.AlreadyInSecrets);

        File.ReadAllText(Settings).Should().NotContain("same");
        BackendSecretsFile.Load(Secrets)["relay"].Should().Be("r");
    }

    [Fact]
    public void Unreadable_secrets_file_leaves_settings_alone()
    {
        File.WriteAllText(Settings, """{"llm":{"api_key":"k"}}""");
        File.WriteAllText(Secrets, "{not json");

        DefaultKeyMigration.Run(_dir).Should().Be(DefaultKeyMigration.Outcome.Failed);

        File.ReadAllText(Settings).Should().Contain("\"k\"");
        File.ReadAllText(Secrets).Should().Be("{not json");
    }

    [Fact]
    public void Nothing_to_do_still_scrubs_a_backup_whose_key_is_already_stored()
    {
        File.WriteAllText(Settings, """{"llm":{"endpoint":"http://x:1","model":"m"}}""");
        BackendSecretsFile.Set(Secrets, "default", "k-old");
        var backup = Settings + ".bak-20200101-000000-pre-key-migration";
        File.WriteAllText(backup, """{"llm":{"endpoint":"http://x:1","api_key":"k-old","model":"m"}}""");
        var kept = Path.Combine(_dir, "backups", "layout-1");
        Directory.CreateDirectory(kept);
        File.WriteAllText(Path.Combine(kept, "settings.json"), """{"llm":{"api_key":"only-in-backup"}}""");

        DefaultKeyMigration.Run(_dir).Should().Be(DefaultKeyMigration.Outcome.NothingToDo);

        File.ReadAllText(backup).Should().NotContain("k-old").And.Contain("\"model\"");
        File.ReadAllText(Path.Combine(kept, "settings.json")).Should().Contain("only-in-backup");
    }

    [Fact]
    public void ConfigLoader_reads_the_migrated_key_from_secrets()
    {
        File.WriteAllText(Settings, """{"llm":{"endpoint":"http://x:1","api_key":"k-two"}}""");
        DefaultKeyMigration.Run(_dir);

        ConfigLoader.ReadDefaultKeyFromSecrets(_dir).Should().Be("k-two");
    }
}

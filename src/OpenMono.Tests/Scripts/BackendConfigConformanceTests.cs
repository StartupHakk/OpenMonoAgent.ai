using System.Diagnostics;
using System.Text.Json.Nodes;
using FluentAssertions;
using OpenMono.Commands;
using Xunit;

namespace OpenMono.Tests.Scripts;

/// <summary>
/// The shell CLI (`openmono config`, jq) and the agent's C# `ConfigCommand` both edit
/// backends.json / backend-secrets.json / settings.json. Each case below runs the same command
/// sequence through both against the same starting files and requires the resulting files
/// (normalized: key order, whitespace) and file modes to match. Skips when bash or jq is missing.
/// </summary>
public sealed class BackendConfigConformanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"openmono-conf-{Guid.NewGuid():N}");
    private readonly string? _savedDataDir = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _savedDataDir);
        try { Directory.Delete(_root, true); } catch { }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "openmono"))
                && File.Exists(Path.Combine(dir.FullName, "scripts", "lib", "backends.sh")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("repo root not found from " + AppContext.BaseDirectory);
    }

    private static bool Have(string tool)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("which", tool)
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
            p!.WaitForExit(3000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    private static readonly string[] Files = ["backends.json", "backend-secrets.json", "settings.json"];

    public static IEnumerable<object[]> Cases()
    {
        object[] Case(string name, string[]? seedBackends, string? seedSettings, params string[] commands)
            => [name, seedBackends is null ? "" : string.Join('\n', seedBackends), seedSettings ?? "", commands];

        yield return Case("set-llm-fields-on-empty-install", null, null,
            "set llm.endpoint http://127.0.0.1:7474",
            "set llm.model model-one",
            "set llm.context_size 32768",
            "set llm.api_key key-one");
        yield return Case("remote-endpoint-creates-relay", null, null,
            "set llm.endpoint http://relay.example:10070",
            "set llm.api_key key-relay");
        yield return Case("first-backend-is-default-then-switch", null, null,
            "backends add a --endpoint http://a.example:1 --model ma --key ka",
            "backends add b --endpoint http://b.example:2 --model mb --key kb",
            "backends set-default b",
            "set llm.model changed",
            "backends set-key a ka2");
        yield return Case("legacy-settings-endpoint-survives-add", null,
            """{ "llm": { "endpoint": "http://old.example:9", "model": "m" }, "web": { "enabled": true } }""",
            "backends add relay --endpoint http://relay.example:1 --model mr");
        yield return Case("ensure-managed-is-idempotent-and-keeps-a-relay-default", null, null,
            "backends add relay --endpoint http://relay.example:1 --model mr --key relay-key",
            "backends ensure-managed --endpoint http://127.0.0.1:7474 --model local-model --context-size 32768 --key-file {DIR}/server.key",
            "backends ensure-managed --endpoint http://127.0.0.1:7474 --model local-model --context-size 32768");
        yield return Case("ensure-managed-fresh-install-becomes-default", null, null,
            "backends ensure-managed --endpoint http://127.0.0.1:7474 --model m --key-file {DIR}/server.key",
            "set llm.endpoint http://relay.example:1");
        yield return Case("remove-default-is-refused-then-allowed", null, null,
            "backends add a --endpoint http://a.example:1 --model ma",
            "backends add b --endpoint http://b.example:2 --model mb",
            "backends remove a",
            "backends set-default b",
            "backends remove a");
        yield return Case("set-context-and-managed-flags", null, null,
            "backends add a --endpoint http://127.0.0.1:7474 --model ma --context-size 4096 --managed local",
            "backends set a --context-size 8192",
            "backends set a --managed none");
        yield return Case("ensure-managed-folds-in-the-seeded-default-for-the-same-server",
            ["""{ "default": { "name": "default", "endpoint": "http://127.0.0.1:7474", "default_model": "seeded-model", "nickname": "Mine", "is_local": true, "default": true }, "_default_backend": "default" }"""],
            null,
            "backends ensure-managed --endpoint http://127.0.0.1:7474 --key-file {DIR}/server.key");
        yield return Case("ensure-managed-adopts-a-hand-added-local-server-and-follows-a-port-change",
            ["""{ "mine": { "name": "mine", "endpoint": "http://127.0.0.1:7474", "is_local": true, "default": true }, "_default_backend": "mine" }"""],
            null,
            "backends ensure-managed --endpoint http://127.0.0.1:7474 --model m1",
            "backends ensure-managed --endpoint http://127.0.0.1:9999 --model m2 --context-size 16384");
        yield return Case("context-thresholds-are-stored-as-fractions", null,
            """{ "context": { "image_tokens": 900 } }""",
            "set context.checkpoint_pct 90",
            "set context.compact_pct 95%",
            "set context.checkpoint_pct 0.875",
            "unset context.compact_pct");
        yield return Case("preexisting-default-entry-is-edited-in-place",
            ["""{ "default": { "name": "default", "endpoint": "http://x.example:1", "is_local": false, "default": true }, "_default_backend": "default" }"""],
            null,
            "set llm.endpoint http://y.example:2",
            "set llm.model mm",
            "set llm.api_key kk");
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ShellAndCSharp_ProduceTheSameFiles(string name, string seedBackends, string seedSettings, string[] commands)
    {
        if (!Have("bash") || !Have("jq")) return;
        var repo = FindRepoRoot();

        var home = Path.Combine(_root, name, "sh-home");
        var shData = Path.Combine(home, ".openmono");
        var csData = Path.Combine(_root, name, "cs-data");
        foreach (var d in new[] { shData, csData })
        {
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "server.key"), "server-key\n");
            if (seedBackends.Length > 0) File.WriteAllText(Path.Combine(d, "backends.json"), seedBackends);
            if (seedSettings.Length > 0) File.WriteAllText(Path.Combine(d, "settings.json"), seedSettings);
        }

        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", csData);
        foreach (var command in commands)
        {
            var shCode = RunShell(repo, home, command.Replace("{DIR}", shData));
            var (_, csCode) = ConfigCommand.Run(Split(command.Replace("{DIR}", csData)));
            (shCode == 0).Should().Be(csCode == 0, $"[{name}] exit status of '{command}' (shell {shCode}, C# {csCode})");
        }

        foreach (var f in Files)
        {
            Normalize(Path.Combine(shData, f)).Should().Be(Normalize(Path.Combine(csData, f)), $"[{name}] {f}");
            var a = Path.Combine(shData, f);
            var b = Path.Combine(csData, f);
            if (f != "backend-secrets.json")
                File.Exists(a).Should().Be(File.Exists(b), $"[{name}] {f} presence");
            if (File.Exists(a) && File.Exists(b) && !OperatingSystem.IsWindows())
                File.GetUnixFileMode(a).Should().Be(File.GetUnixFileMode(b), $"[{name}] {f} mode");
        }
    }

    private static string[] Split(string command) => command.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static int RunShell(string repo, string home, string command)
    {
        var psi = new ProcessStartInfo("bash", $"\"{Path.Combine(repo, "openmono")}\" config {command}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = repo,
        };
        psi.Environment["HOME"] = home;
        psi.Environment.Remove("OPENMONO_DATA_DIR");
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit(60_000);
        return p.ExitCode;
    }

    /// <summary>Canonical text of a JSON file: sorted keys, compact; "(absent)" when missing.</summary>
    private static string Normalize(string path)
    {
        if (!File.Exists(path)) return "(absent)";
        // The shell CLI leaves an empty secrets file behind where the agent creates none.
        if (Path.GetFileName(path) == "backend-secrets.json" && File.ReadAllText(path).Trim() == "{}") return "(absent)";
        return Canon(JsonNode.Parse(File.ReadAllText(path)))?.ToJsonString() ?? "null";
    }

    private static JsonNode? Canon(JsonNode? n) => n switch
    {
        JsonObject o => new JsonObject(o.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => KeyValuePair.Create(kv.Key, Canon(kv.Value)))),
        JsonArray a => new JsonArray(a.Select(Canon).ToArray()),
        null => null,
        _ => n.DeepClone(),
    };
}

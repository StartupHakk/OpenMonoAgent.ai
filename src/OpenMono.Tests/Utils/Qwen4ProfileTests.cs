using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Llm;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Tests.Utils;

public class Qwen4ProfileTests
{
    [Fact]
    public void Selector_SelfTest_CoversMockedTiers()
    {
        var root = FindRepoRoot();
        var script = Path.Combine(root, "scripts", "qwen4.sh");
        File.Exists(script).Should().BeTrue();

        var psi = new ProcessStartInfo("bash", $"\"{script}\" self-test")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(120_000).Should().BeTrue();
        proc.ExitCode.Should().Be(0, stdout + stderr);
        stdout.Should().Contain("self-test ok");
        stdout.Should().Contain("ram96");
        stdout.Should().Contain("ram128");
        stdout.Should().Contain("vram64");
        stdout.Should().Contain("2x32");
    }

    [Fact]
    public void Qwen4_OmitsReasoningEffort_Qwen38_DoesNot()
    {
        ModelReasoningProfile.OmitsReasoningEffort("Qwen4-35B-A3B").Should().BeTrue();
        ModelReasoningProfile.OmitsReasoningEffort("Qwen3.8-27B").Should().BeFalse();
        ModelReasoningProfile.Resolve("Qwen4-35B-A3B").Kind.Should().Be(ReasoningKind.None);
        ModelReasoningProfile.Resolve("Qwen3.8-27B").Kind.Should().Be(ReasoningKind.EffortLevels);
    }

    [Fact]
    public void Qwen4_RequestBody_HasNoReasoningEffort()
    {
        var messages = new List<Message> { new() { Role = MessageRole.User, Content = "ping" } };
        var options = new LlmOptions
        {
            Model = "Qwen4-35B-A3B",
            Temperature = 1.0,
            TopP = 0.95,
            TopK = 20,
            PresencePenalty = 0,
            MaxTokens = 16384,
            EnableThinking = true,
            ReasoningEffort = "high",
        };

        var body = (Dictionary<string, object?>)OpenAiCompatClient.BuildRequestBody(
            messages, tools: null, options, configModel: "Qwen4-35B-A3B");

        body.ContainsKey("reasoning_effort").Should().BeFalse();
        body["temperature"].Should().Be(1.0);
        body["presence_penalty"].Should().Be(0.0);
        if (body["chat_template_kwargs"] is Dictionary<string, object?> kwargs)
            kwargs.ContainsKey("reasoning_effort").Should().BeFalse();
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "scripts", "qwen4.sh")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not find scripts/qwen4.sh from the test output directory.");
    }
}

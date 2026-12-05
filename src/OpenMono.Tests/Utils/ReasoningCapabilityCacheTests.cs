using FluentAssertions;
using OpenMono.Utils;

namespace OpenMono.Tests.Utils;

public class ReasoningCapabilityCacheTests
{
    [Fact]
    public void Load_IgnoresEntriesWithOldProbeVersion()
    {
        var dir = Path.Combine(Path.GetTempPath(), "om-rcache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // An entry written by an older probe (no ProbeVersion -> deserializes to 0).
            File.WriteAllText(Path.Combine(dir, "reasoning-capabilities.json"), """
            {
              "http://localhost:8080|qwen3.8": {
                "ReasoningFormat": "none",
                "ReasoningInContent": false,
                "HasThinkingTemplate": false,
                "EffortLevels": ["low"],
                "EffortDefaultLevel": null,
                "ContextWindow": null
              }
            }
            """);

            var cache = new ReasoningCapabilityCache(dir);

            cache.Get("http://localhost:8080", "qwen3.8").Should().BeNull();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void Set_ThenGet_ReturnsObjectInitializerEntry()
    {
        var info = new ServerReasoningInfo
        {
            ReasoningFormat = "none",
            ReasoningInContent = false,
            HasThinkingTemplate = false,
        };

        var cache = new ReasoningCapabilityCache();

        cache.Set("http://localhost:8080", "qwen3.8", info);

        cache.Get("http://localhost:8080", "qwen3.8").Should().BeSameAs(info);
    }

    [Fact]
    public void Load_KeepsEntryWithCurrentProbeVersion()
    {
        var dir = Path.Combine(Path.GetTempPath(), "om-rcache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "reasoning-capabilities.json"), $$"""
            {
              "http://localhost:8080|qwen3.8": {
                "ProbeVersion": {{ServerReasoningInfo.CurrentProbeVersion}},
                "ReasoningFormat": "none",
                "ReasoningInContent": false,
                "HasThinkingTemplate": false,
                "EffortLevels": ["low"],
                "EffortDefaultLevel": null,
                "ContextWindow": null
              }
            }
            """);

            var cache = new ReasoningCapabilityCache(dir);

            var loaded = cache.Get("http://localhost:8080", "qwen3.8");
            loaded.Should().NotBeNull();
            loaded!.ProbeVersion.Should().Be(ServerReasoningInfo.CurrentProbeVersion);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }
}
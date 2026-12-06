using FluentAssertions;
using OpenMono.Llm;
using OpenMono.Utils;
using Xunit;

namespace OpenMono.Tests.Utils;

public class InferenceProbeGuardTests
{
    [Theory]
    [InlineData("http://localhost:7474", true)]
    [InlineData("http://127.0.0.1:7474/v1", true)]
    [InlineData("http://host.docker.internal:7474", true)]
    [InlineData("http://127.0.0.1:51234", false)]
    [InlineData("http://llama:7474", false)]
    public void Suite_blocks_only_the_local_inference_server(string endpoint, bool blocked)
        => InferenceProbeGuard.IsBlocked(endpoint).Should().Be(blocked);

    [Fact]
    public async Task Blocked_probes_behave_like_an_unreachable_server()
    {
        (await ReasoningCapabilityCache.ProbeAsync("http://127.0.0.1:7474", null, CancellationToken.None)).Should().BeNull();
        (await ModelCatalog.FetchAsync("http://localhost:7474", null, CancellationToken.None)).Should().BeEmpty();
        (await ModelCatalog.ProbeContextWindowsAsync("http://localhost:7474", null, CancellationToken.None)).Should().BeEmpty();
        var probes = await ModelCatalog.ProbeAsync([("local", "http://localhost:7474", null)], CancellationToken.None);
        probes["local"].Ok.Should().BeFalse();
    }
}

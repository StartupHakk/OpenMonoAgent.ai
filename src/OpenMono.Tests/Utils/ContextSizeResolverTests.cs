using FluentAssertions;
using OpenMono.Utils;

namespace OpenMono.Tests.Utils;

public class ContextSizeResolverTests
{
    [Fact]
    public void ResolveStartupContextSize_ExplicitlyConfigured_KeepsConfiguredValue()
    {
        ContextSizeResolver
            .ResolveStartupContextSize(131072, 65536, explicitlyConfigured: true)
            .Should().Be(65536);
    }

    [Fact]
    public void ResolveStartupContextSize_NotExplicit_UsesServerValue()
    {
        ContextSizeResolver
            .ResolveStartupContextSize(131072, 65536, explicitlyConfigured: false)
            .Should().Be(131072);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(512)]
    public void ResolveStartupContextSize_NotExplicit_WithUnusableServerValue_KeepsConfigured(int? serverCtx)
    {
        ContextSizeResolver
            .ResolveStartupContextSize(serverCtx, 8192, explicitlyConfigured: false)
            .Should().Be(8192);
    }
}
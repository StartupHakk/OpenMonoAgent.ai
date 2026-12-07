using FluentAssertions;
using OpenMono.Config;
using OpenMono.Utils;

namespace OpenMono.Tests.Utils;

public class ContextSizeResolverTests
{
    [Fact]
    public void Resolve_ExplicitlyConfigured_CapsTheServerValue()
    {
        ContextSizeResolver.Resolve(131072, contextSizeExplicit: true, configuredCtx: 65536)
            .Should().Be((65536, ContextSizeSource.Configured));
    }

    [Fact]
    public void Resolve_NotExplicit_UsesServerValue()
    {
        ContextSizeResolver.Resolve(131072, contextSizeExplicit: false, configuredCtx: 65536)
            .Should().Be((131072, ContextSizeSource.Server));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(512)]
    public void Resolve_NotExplicit_WithUnusableServerValue_IsUnknown_NeverTheBuiltInDefault(int? serverCtx)
    {
        ContextSizeResolver.Resolve(serverCtx, contextSizeExplicit: false, configuredCtx: 8192)
            .Should().Be((0, ContextSizeSource.Unknown));
    }
}

using System.Runtime.CompilerServices;
using OpenMono.Utils;

namespace OpenMono.Tests;

internal static class TestProbeDefaults
{
    /// <summary>The default local inference port. Nothing in the suite may probe it.</summary>
    internal const int DefaultInferencePort = 7474;

    /// <summary>
    /// No test may reach a real inference server through the live context-window probe (a
    /// llama-server on the test host would otherwise change test windows). Tests that exercise
    /// the probe inject their own via <c>ConversationLoop.LiveContextProbe</c>.
    /// </summary>
    [ModuleInitializer]
    internal static void DisableLiveContextProbe()
        => ContextWindowProbe.Override = (_, _, _) => Task.FromResult<int?>(null);

    /// <summary>
    /// Session creation and the model menu probe the configured endpoint (/props,
    /// /v1/models, /slots). Many tests use the default config, whose endpoint is the
    /// local inference server, so without this every such test sent unauthenticated
    /// requests to a real server running on the developer's machine. Tests that probe
    /// a stub server use their own ephemeral port and are unaffected.
    /// </summary>
    [ModuleInitializer]
    internal static void BlockProbesOfTheLocalInferenceServer()
        => InferenceProbeGuard.Blocks = IsLocalInferenceServer;

    internal static bool IsLocalInferenceServer(string endpoint) =>
        LoopbackAlias.IsLoopbackEndpoint(endpoint)
        && Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
        && uri.Port == DefaultInferencePort;
}

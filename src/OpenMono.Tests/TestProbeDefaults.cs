using System.Runtime.CompilerServices;
using OpenMono.Utils;

namespace OpenMono.Tests;

internal static class TestProbeDefaults
{
    /// <summary>
    /// No test may reach a real inference server through the live context-window probe (a
    /// llama-server on the test host would otherwise change test windows). Tests that exercise
    /// the probe inject their own via <c>ConversationLoop.LiveContextProbe</c>.
    /// </summary>
    [ModuleInitializer]
    internal static void DisableLiveContextProbe()
        => ContextWindowProbe.Override = (_, _, _) => Task.FromResult<int?>(null);
}

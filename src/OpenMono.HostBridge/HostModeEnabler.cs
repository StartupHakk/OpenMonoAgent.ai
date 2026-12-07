namespace OpenMono.HostBridge;

/// <summary>
/// Enables host mode on the agent session through the ACP host toggle (the same call the
/// editor extension makes; the agent pairs with the host daemon). The bridge refuses to
/// run a host task when this fails instead of showing HOST:ON over a sandboxed session.
/// </summary>
public static class HostModeEnabler
{
    public static async Task<(bool Enabled, string Error)> EnableAsync(
        AcpClient acp, string baseUrl, string sessionId, int timeoutSeconds, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            var (enabled, queued, error) = await acp.SetHostAsync(baseUrl, sessionId, "on", timeout.Token);
            if (enabled)
                return (true, "");
            if (queued)
                return (false, "a turn is running on this session; host mode was queued, not enabled");
            return (false, string.IsNullOrWhiteSpace(error) ? "the agent did not enable host mode" : error!);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, $"no answer within {timeoutSeconds}s (pair request not approved, or the host daemon is not running)");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return (false, ex.Message);
        }
    }
}

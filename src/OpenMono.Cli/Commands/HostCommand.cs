using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Commands;

/// <summary>
/// Host scope: sandboxed (workspace-only tools) vs whole-machine (HOST_EXEC
/// relayed to a host-bridge daemon). When the launcher started a daemon for
/// this run, the session is already paired and <c>on</c> is a no-op; otherwise
/// <c>on</c> pairs against a running daemon. The HOST:ON/OFF status-bar chip
/// (AnsiPainter) is the always-visible counterpart; clicking it runs /host on|off.
/// In the interactive TUI, <c>on</c> always asks first (see ConfirmHostOnAsync).
/// </summary>
public sealed class HostCommand : ICommand
{
    // Seams for tests: the daemon probe and the pairing call. Production uses the
    // real daemon client; tests script both so no daemon or pairing is needed.
    internal Func<CancellationToken, Task<OpenMono.HostBridge.PingResponse>> PingDaemon { get; init; }
        = HostGatewayBootstrap.PingDaemonAsync;
    internal Func<SessionState, CancellationToken, Task<(HostGateway? Gateway, string? Error)>> Pair { get; init; }
        = HostGatewayBootstrap.TryPairAsync;
    internal Func<string> DaemonUrl { get; init; } = HostGatewayBootstrap.ResolveBaseUrl;

    public const string TurnOnOption = "Turn Host On";
    public const string RetryOption = "Retry";
    public const string CancelOption = "Cancel";

    public string Name => "host";
    public string Description => "Show or switch host scope (sandboxed vs whole-machine)";
    public CommandType Type => CommandType.Local;

    public async Task ExecuteAsync(string[] args, CommandContext context, CancellationToken ct)
    {
        var sub = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "status";
        var gateway = HostGatewayRegistry.Get(context.Session.Id);

        switch (sub)
        {
            case "status":
            case "":
                if (gateway is { IsPaired: true } && !await gateway.IsPairingLiveAsync(ct))
                    context.Renderer.WriteInfo(
                        "HOST:STALE — the agent still holds a pairing token, but the host daemon no longer " +
                        "recognizes it (the daemon restarted or revoked it). Run: /host on to re-pair.");
                else if (gateway is { IsPaired: true })
                    context.Renderer.WriteInfo(
                        $"HOST:ON — paired to {gateway.BaseUrl} (run as {gateway.RunAs}, sudo={gateway.Sudo}). " +
                        "Host actions go through a HOST EXECUTION consent card, run on bare metal, audited + policy-gated." +
                        (gateway.SessionAllowsAll ? " Allow-all is active for this session." : "") +
                        (gateway.SessionDeniesAll ? " Deny-all is active for this session." : ""));
                else
                    context.Renderer.WriteInfo(
                        "HOST:OFF — sandboxed: workspace-only tools, no host access. " +
                        "Turn it on with: /host on (needs the host daemon running: openmono host daemon)");
                break;

            case "on":
                if (gateway is { IsPaired: true } && await gateway.IsPairingLiveAsync(ct))
                {
                    context.Renderer.WriteInfo($"HOST:ON already — paired to {gateway.BaseUrl}.");
                    break;
                }
                if (gateway is { IsPaired: true })
                {
                    // Stale token (daemon restarted or revoked us): the daemon
                    // would reject every exec with it, so drop it locally and
                    // re-pair instead of no-opping on the dead state.
                    context.Renderer.WriteInfo("Existing pairing is stale (daemon restarted?) — re-pairing ...");
                    HostGatewayRegistry.Unregister(context.Session.Id);
                    gateway.Dispose();
                }
                // Turning Host On always goes through a prompt in the interactive
                // TUI (typed /host on or a click on the HOST chip): confirm when the
                // daemon is up, or explain how to start it and offer a retry.
                if (context.Renderer.Interactive && !await ConfirmHostOnAsync(context, ct))
                {
                    context.Renderer.WriteInfo("HOST:OFF — unchanged.");
                    break;
                }
                context.Renderer.WriteInfo($"Pairing with host daemon at {DaemonUrl()} ...");
                if (!HostGatewayBootstrap.HasCredential())
                {
                    // Request mode: pairing now waits for a host-side
                    // approval, so hand the operator the exact command
                    // before the wait starts instead of failing silently.
                    context.Renderer.WriteInfo(
                        $"This sandbox has no pairing credential, so the daemon will treat this as a " +
                        $"pair *request*. On the host machine run: openmono host approve {context.Session.Id} " +
                        "(or: openmono host requests to see pending ones).");
                }
                var (paired, error) = await Pair(context.Session, ct);
                if (paired is null)
                {
                    context.Renderer.WriteError("Could not pair: " + (error ?? "unknown error"));
                    break;
                }
                await Settings(context).SetHostEnabledAsync(true, ct);
                context.Renderer.WriteInfo(
                    $"HOST:ON — paired to {paired.BaseUrl} (run as {paired.RunAs}, sudo={paired.Sudo}). " +
                    "Every host command now shows a HOST EXECUTION card before running on bare metal.");
                break;

            case "off":
                if (gateway is null || !gateway.IsPaired)
                {
                    context.Renderer.WriteInfo("HOST:OFF already — sandboxed to the workspace.");
                    break;
                }
                await gateway.UnpairAsync(ct);
                HostGatewayRegistry.Unregister(context.Session.Id);
                gateway.Dispose();
                await Settings(context).SetHostEnabledAsync(false, ct);
                context.Renderer.WriteInfo("HOST:OFF — pairing revoked, back to workspace-only tools.");
                break;

            default:
                context.Renderer.WriteInfo("Usage: /host [status|on|off]");
                break;
        }
    }

    /// <summary>
    /// The Host On prompt. Daemon running: confirm, then the caller pairs (the
    /// host may still have to approve the pair request). Daemon not running: say
    /// so, give the exact host-side start command (a sandbox cannot start a host
    /// process) and offer Retry; a retry that finds the daemon goes on to pairing.
    /// Cancel, Esc or a single Ctrl+C declines and Host stays Off.
    /// </summary>
    internal async Task<bool> ConfirmHostOnAsync(CommandContext context, CancellationToken ct)
    {
        var r = context.Renderer;
        var url = DaemonUrl();
        using var scope = r.BeginCancellablePrompts();
        try
        {
            var retried = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var ping = await PingDaemon(ct);
                if (ping.Daemon)
                {
                    if (retried)
                    {
                        r.WriteInfo($"Host daemon is up at {url}.");
                        return true;
                    }
                    var pick = await r.SelectOptionAsync(
                        $"Turn Host On? The host daemon is running at {url}. This session will pair with it " +
                        "(the host may ask you to approve the pairing), and every host command still asks " +
                        "for your approval first.",
                        [TurnOnOption, CancelOption], 0, ct);
                    return pick == TurnOnOption;
                }

                var why = ping.Reachable
                    ? $"Something answers at {url}, but it is not the host daemon (wrong port or another service)."
                    : $"The host daemon isn't running at {url}.";
                var again = await r.SelectOptionAsync(
                    $"{why} It can't be started from inside this sandbox — on the host machine run: " +
                    $"{HostGatewayBootstrap.StartDaemonCommand(url)}  then choose Retry.",
                    [RetryOption, CancelOption], 0, ct);
                if (again != RetryOption) return false;
                retried = true;
            }
        }
        catch (OpenMono.Rendering.PromptCancelledException)
        {
            return false;
        }
    }

    private static OpenMono.Session.SessionSettings Settings(CommandContext context)
        => context.Session.Settings
            ??= OpenMono.Session.SessionSettings.Attach(context.Session, "tui");
}

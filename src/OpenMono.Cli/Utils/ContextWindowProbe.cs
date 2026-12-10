using System.Net.Http.Headers;
using System.Text.Json;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;

namespace OpenMono.Utils;

/// <summary>
/// Live re-measurement of the window the session's backend serves right now: one
/// <c>/props</c> request with a short timeout, read with the same n_ctx rule as every other
/// probe (<see cref="ContextProbeRules"/>) and resolved with
/// <see cref="ContextSizeResolver.Resolve"/>, so an explicitly configured
/// <c>llm.context_size</c> still caps it (a backend's own <c>context_size</c> is only the
/// fallback when the server reports nothing). Run at the start of every turn and before every
/// retry. A failed probe (timeout, no
/// <c>/props</c>, unparsable) keeps the last known value and never fails the turn.
/// </summary>
public static class ContextWindowProbe
{
    /// <summary>Per-probe budget. Kept short: the probe runs on every turn and retry.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>Returns the server's per-slot n_ctx, or null when it could not be measured.</summary>
    public delegate Task<int?> Probe(string endpoint, string? apiKey, CancellationToken ct);

    /// <summary>Process-wide replacement for <see cref="ProbePropsAsync"/> (test seam).</summary>
    public static Probe? Override { get; set; }

    private static readonly HttpClient Http = new() { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    /// <summary>The outcome of one refresh: the window before and after, and whether a probe answered.</summary>
    public readonly record struct Refresh(int OldSize, int NewSize, bool Measured)
    {
        public bool Changed => NewSize != OldSize;
        public bool Shrank => NewSize < OldSize;
    }

    public static async Task<int?> ProbePropsAsync(string endpoint, string? apiKey, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{LoopbackAlias.Apply(endpoint).TrimEnd('/')}/props");
            if (!string.IsNullOrWhiteSpace(apiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token);
            if (!response.IsSuccessStatusCode)
                return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
            return ContextProbeRules.TryReadPropsContext(doc.RootElement, out var ctx, out _) ? ctx : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Re-measures the session's window and writes it to <see cref="SessionState.EffectiveContext"/>.
    /// When it shrank, records the previous size as the window the session last ran with and sets
    /// <see cref="SessionMetadata.WindowReconcilePending"/>, so the loop's reconcile step folds the
    /// history before the next request when it no longer fits. No-op until a window has been
    /// resolved for the session (the first resolve measures it anyway).
    /// </summary>
    public static async Task<Refresh> RefreshAsync(
        SessionState session, AppConfig config, BackendRegistry? registry, Probe? probe, CancellationToken ct)
    {
        var current = session.EffectiveContext;
        if (current is null || string.IsNullOrWhiteSpace(current.Endpoint))
            return new Refresh(0, 0, false);

        int? measured;
        try
        {
            measured = await (probe ?? Override ?? ProbePropsAsync)(current.Endpoint, ResolveApiKey(session, registry, config), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Debug($"[OMA_CTX] live window probe failed ({ex.GetType().Name}) — keeping {current.Size}");
            measured = null;
        }
        if (measured is null)
            return new Refresh(current.Size, current.Size, false);

        var activeName = !string.IsNullOrWhiteSpace(session.ActiveBackend) && registry?.Has(session.ActiveBackend) == true
            ? session.ActiveBackend!
            : registry?.DefaultName;
        var (capExplicit, capValue) = ContextSizeResolver.CapForMeasured(
            config.Llm,
            activeName is null ? null : registry!.Get(activeName),
            registry is null || string.Equals(activeName, registry.DefaultName, StringComparison.OrdinalIgnoreCase));
        var (size, source) = ContextSizeResolver.Resolve(measured, capExplicit, capValue);
        if (size <= 0)
            return new Refresh(current.Size, current.Size, false);

        if (size != current.Size || source != current.Source)
        {
            session.EffectiveContext = current with { Size = size, Source = source, ProbedAtUtc = DateTime.UtcNow };
            // The cached resolve for this endpoint/model describes the old window.
            ContextResolver.Shared.Invalidate(current.Endpoint, current.Model);
            if (size < current.Size)
            {
                session.Meta.PersistedContextSize = current.Size;
                session.Meta.WindowReconcilePending = true;
            }
            Log.Info($"[OMA_CTX] live window {current.Size} -> {size} ({ContextResolver.SourceName(source)}, server n_ctx {measured})");
        }
        return new Refresh(current.Size, size, true);
    }

    private static string? ResolveApiKey(SessionState session, BackendRegistry? registry, AppConfig config)
    {
        if (registry is null)
            return config.Llm.ApiKey;
        var name = !string.IsNullOrWhiteSpace(session.ActiveBackend) && registry.Has(session.ActiveBackend)
            ? session.ActiveBackend!
            : registry.DefaultName;
        var key = registry.GetKey(name);
        if (string.IsNullOrWhiteSpace(key) && string.Equals(name, registry.DefaultName, StringComparison.OrdinalIgnoreCase))
            return config.Llm.ApiKey;
        return key;
    }
}

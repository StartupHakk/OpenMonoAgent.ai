using System.Collections.Generic;
using System.Linq;
using OpenMono.Llm;
using OpenMono.Rendering;
using OpenMono.Tools;

namespace OpenMono.Commands;

/// <summary>
/// Lists configured inference backends and switches the active backend for the current
/// session. The selected backend's endpoint + model become the target for all subsequent
/// turns. API keys are stored in-memory only (never written to disk).
///
///   /models                 - interactive menu (TUI: numbered keys; terminal: numbered prompt)
///   /models list            - non-interactive listing of all backends
///   /models add NAME endpoint [--model=NAME] [--nickname=NAME]
///   /models remove NAME
///   /models set NAME        - switch to NAME (prompts for key if none stored)
///   /models gateway NAME URL|none - set or clear the web gateway used while NAME is active
///   /models NAME            - same as set
/// </summary>
public sealed class ModelsCommand : ICommand
{
    public string Name => "models";
    public string Description => "List backends, add/remove, or switch the active inference backend";
    public CommandType Type => CommandType.Local;

    public async Task ExecuteAsync(string[] args, CommandContext context, CancellationToken ct)
    {
        var registry = context.BackendRegistry;
        var pool = context.LlmClientPool;

        if (registry is null)
        {
            context.Renderer.WriteError("Backend registry not available in this context.");
            return;
        }

        var arg = args.Length > 0 ? string.Join(' ', args).Trim() : "";

        if (string.IsNullOrEmpty(arg))
        {
            await ShowMenuAsync(context, registry, ct);
            return;
        }

        var parts = arg.Split(' ', 2);
        var sub = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1].Trim() : "";

        switch (sub)
        {
            case "list":
                await ShowListAsync(context, registry, ct);
                return;

            case "add":
                await AddBackendAsync(context, registry, rest, ct);
                return;

            case "gateway":
                await SetGatewayAsync(context, registry, rest, ct);
                return;

            case "remove":
                if (string.IsNullOrEmpty(rest))
                {
                    context.Renderer.WriteWarning("Usage: /models remove NAME");
                    return;
                }
                if (!registry.Has(rest))
                {
                    context.Renderer.WriteWarning($"Unknown backend '{rest}'.");
                    return;
                }
                registry.Remove(rest);
                pool?.Invalidate(rest);
                context.Renderer.WriteInfo($"Backend '{rest}' removed.");
                return;

            case "set":
            case "":
                // "/models NAME" or "/models set NAME" — NAME may be a name or nickname
                if (string.IsNullOrEmpty(rest))
                {
                    context.Renderer.WriteWarning("Usage: /models set NAME  (or just /models for the menu)");
                    return;
                }
                var resolved = registry.Resolve(rest);
                if (resolved is null)
                {
                    context.Renderer.WriteWarning($"Unknown backend '{rest}'. Use /models list to see available backends.");
                    return;
                }
                await SwitchBackendAsync(context, registry, resolved.Name, ct);
                return;

            default:
                context.Renderer.WriteWarning(
                    "Usage: /models | /models list | /models add NAME endpoint | " +
                    "/models remove NAME | /models set NAME | /models gateway NAME URL|none");
                return;
        }
    }

    private async Task ShowListAsync(CommandContext context, BackendRegistry registry, CancellationToken ct)
    {
        var backends = registry.All;
        if (backends.Count == 0)
        {
            context.Renderer.WriteWarning("No backends configured. Use /models add NAME endpoint to add one.");
            return;
        }

        var probes = await ProbeBackendsAsync(registry, ct);

        context.Renderer.WriteInfo("Configured backends:");
        foreach (var b in backends)
        {
            var marker = string.Equals(b.Name, context.Session.ActiveBackend, StringComparison.OrdinalIgnoreCase) ? "->" : "  ";
            context.Renderer.WriteInfo($"  {marker} {Describe(b, registry, probes.GetValueOrDefault(b.Name))}");
        }
        context.Renderer.WriteInfo("");
        context.Renderer.WriteInfo("Switch with: /models set NAME  (type /models then a space to see suggestions)");
    }

    /// <summary>Probes every backend's <c>/v1/models</c> endpoint; maps name → probe result.</summary>
    private static Task<Dictionary<string, ModelCatalog.BackendProbe>> ProbeBackendsAsync(
        BackendRegistry registry, CancellationToken ct)
        => ModelCatalog.ProbeAsync(
            registry.All.Select(b => (b.Name, b.Endpoint, registry.GetKey(b.Name))), ct);

    /// <summary>
    /// Renders a backend row as "[nickname-or-name] &lt;model&gt;  endpoint [key]".
    /// The model slot shows the backend's default model, <c>MULTI (N)</c> for a reachable
    /// server advertising several models with no single default, or <c>OFFLINE</c> when the
    /// endpoint cannot be reached.
    /// </summary>
    private static string Describe(BackendDefinition b, BackendRegistry reg, ModelCatalog.BackendProbe? probe)
    {
        var label = string.IsNullOrWhiteSpace(b.Nickname) ? b.Name : b.Nickname;
        var model = probe is { Ok: false } ? "OFFLINE"
            : !string.IsNullOrWhiteSpace(b.DefaultModel) ? b.DefaultModel
            : probe is { Ok: true, IsMulti: true } ? $"MULTI ({probe.Models.Count})"
            : "(no default model)";
        var keyStatus = reg.HasKey(b.Name) ? " [key]" : "";
        var gateway = string.IsNullOrEmpty(b.WebGateway) ? ""
            : $"  web_gateway={b.WebGateway}{(reg.HasWebGatewayKey(b.Name) ? " [gateway key]" : "")}";
        return $"[{label}] {model}  {b.Endpoint}{keyStatus}{gateway}";
    }

    private async Task ShowMenuAsync(CommandContext context, BackendRegistry registry, CancellationToken ct)
    {
        var backends = registry.All.ToList();
        if (backends.Count == 0)
        {
            context.Renderer.WriteWarning("No backends configured. Use /models add NAME endpoint to add one.");
            return;
        }

        var probes = await ProbeBackendsAsync(registry, ct);

        var choices = backends.Select(b => Describe(b, registry, probes.GetValueOrDefault(b.Name))).ToList();

        // Standardized selection menu (TUI: input-lane overlay; terminal: numbered prompt).
        var activeIdx = backends.FindIndex(b =>
            string.Equals(b.Name, context.Session.ActiveBackend, StringComparison.OrdinalIgnoreCase));
        if (activeIdx < 0) activeIdx = 0;

        var picked = await context.Renderer.SelectOptionAsync("Select backend", choices, activeIdx, ct);
        if (picked is null)
        {
            context.Renderer.WriteInfo("Backend selection cancelled.");
            return;
        }

        for (var i = 0; i < backends.Count; i++)
        {
            if (string.Equals(choices[i], picked, StringComparison.Ordinal))
            {
                await SwitchBackendAsync(context, registry, backends[i].Name, ct);
                return;
            }
        }
    }

    private async Task AddBackendAsync(CommandContext context, BackendRegistry registry, string rest, CancellationToken ct)
    {
        var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            context.Renderer.WriteWarning("Usage: /models add NAME endpoint [--model=NAME] [--nickname=N] [--web-gateway=URL]");
            return;
        }

        var name = parts[0];
        var endpoint = parts.Length > 1 ? parts[1] : "";

        if (string.IsNullOrEmpty(endpoint))
        {
            context.Renderer.WriteWarning("Usage: /models add NAME endpoint [--model=NAME]");
            return;
        }

        if (registry.Has(name))
        {
            context.Renderer.WriteWarning($"Backend '{name}' already exists. Use /models set NAME to switch.");
            return;
        }

        if (WebGatewayUrl.IsReservedName(name))
        {
            context.Renderer.WriteWarning($"Backend name must not end with '{BackendSecretsFile.WebGatewaySuffix}'.");
            return;
        }

        string? defaultModel = null, nickname = null, webGateway = null;
        foreach (var p in parts.Skip(2))
        {
            if (p.StartsWith("--model=", StringComparison.OrdinalIgnoreCase))
                defaultModel = p["--model=".Length..].Trim();
            else if (p.StartsWith("--nickname=", StringComparison.OrdinalIgnoreCase))
                nickname = p["--nickname=".Length..].Trim();
            else if (p.StartsWith("--web-gateway=", StringComparison.OrdinalIgnoreCase))
            {
                if (!WebGatewayUrl.TryNormalize(p["--web-gateway=".Length..], out webGateway))
                {
                    context.Renderer.WriteWarning("--web-gateway must be an absolute http(s) URL.");
                    return;
                }
            }
        }

        var def = new BackendDefinition
        {
            Name = name,
            Endpoint = endpoint,
            DefaultModel = defaultModel,
            Nickname = string.IsNullOrEmpty(nickname) ? null : nickname,
            IsLocal = endpoint.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase),
            WebGateway = webGateway,
        };

        registry.Add(def);

        if (!def.IsLocal)
        {
            var key = await PromptForKeyAsync(context, name, ct);
            if (!string.IsNullOrEmpty(key))
            {
                registry.SetKey(name, key);
                context.Renderer.WriteInfo($"Key stored in memory for '{name}' (lost on restart).");
            }
        }

        if (webGateway is not null)
            await PromptForGatewayKeyAsync(context, registry, name, ct);

        context.Renderer.WriteInfo($"Backend '{name}' added: {endpoint}");
        context.Renderer.WriteInfo($"Default model: {def.DefaultModel ?? "(none)"}");
        if (webGateway is not null)
            context.Renderer.WriteInfo($"Web gateway: {webGateway}");
    }

    /// <summary>
    /// "/models gateway NAME URL|none": sets or clears the web gateway used while NAME is the
    /// active backend. Same validation and key naming as the CLI and the ACP API; the key is
    /// asked for with a masked prompt and never shown. Like other /models edits this changes
    /// the running registry only; persist with <c>openmono config backends set</c>.
    /// </summary>
    internal async Task SetGatewayAsync(CommandContext context, BackendRegistry registry, string rest, CancellationToken ct)
    {
        var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            context.Renderer.WriteWarning("Usage: /models gateway NAME URL|none");
            return;
        }
        var resolved = registry.Resolve(parts[0]);
        if (resolved is null)
        {
            context.Renderer.WriteWarning($"Unknown backend '{parts[0]}'.");
            return;
        }
        if (!WebGatewayUrl.TryNormalize(parts[1], out var url))
        {
            context.Renderer.WriteWarning("The web gateway must be an absolute http(s) URL (or none).");
            return;
        }
        registry.Add(resolved with { WebGateway = url });
        GatewayCapabilities.ResetCache();
        if (url is null)
        {
            registry.SetWebGatewayKey(resolved.Name, null);
            context.Renderer.WriteInfo($"Web gateway cleared for '{resolved.Name}' (web tools use the global gateway).");
            return;
        }
        await PromptForGatewayKeyAsync(context, registry, resolved.Name, ct);
        context.Renderer.WriteInfo($"Web gateway for '{resolved.Name}': {url}");
    }

    private async Task PromptForGatewayKeyAsync(CommandContext context, BackendRegistry registry, string name, CancellationToken ct)
    {
        var key = await PromptForKeyAsync(context, name, ct, $"Web gateway key for '{name}' (Enter = use the backend key):");
        if (string.IsNullOrEmpty(key)) return;
        registry.SetWebGatewayKey(name, key);
        context.Renderer.WriteInfo($"Gateway key stored in memory for '{name}' (lost on restart; " +
                                   "persist with: openmono config backends set NAME --web-gateway-key ...).");
    }

    private async Task SwitchBackendAsync(CommandContext context, BackendRegistry registry, string name, CancellationToken ct)
    {
        if (!registry.Has(name))
        {
            context.Renderer.WriteWarning($"Unknown backend '{name}'. Use /models list to see available backends.");
            return;
        }

        var def = registry.Get(name)!;

        if (!registry.HasKey(name) && !def.IsLocal)
        {
            var key = await PromptForKeyAsync(context, name, ct);
            if (string.IsNullOrEmpty(key))
            {
                context.Renderer.WriteWarning($"No API key provided for '{name}' and it is not a local backend.");
                return;
            }
            registry.SetKey(name, key);
        }

        context.LlmClientPool?.Invalidate(name);

        // Re-probe reasoning capabilities for the new backend's endpoint (its own
        // in-memory key; the config key only ever fits the default backend) so the
        // pipeline's clamp step sees fresh data. Best-effort: a dead endpoint just
        // leaves the heuristic profile in place.
        var isDefaultBackend = string.Equals(name, registry.DefaultName, StringComparison.OrdinalIgnoreCase);
        var apiKey = registry.HasKey(name) ? registry.GetKey(name)
            : isDefaultBackend ? context.Config.Llm.ApiKey : null;
        context.Config.Capabilities.Invalidate(def.Endpoint, def.DefaultModel);
        var info = await OpenMono.Utils.ReasoningCapabilityCache.ProbeAsync(def.Endpoint, apiKey, ct);
        if (info is not null)
            context.Config.Capabilities.Set(def.Endpoint, def.DefaultModel, info);

        // Same switch pipeline as the ACP endpoint and /model: backend + model move
        // as one settings mutation (revision bump, write-through, broadcasts), the
        // session's context window is re-resolved against the new backend, and a
        // shrink below the forward estimate flags the session for a pre-turn fold.
        var settings = context.Session.Settings
            ??= OpenMono.Session.SessionSettings.Attach(
                context.Session, "tui",
                reasoningProfile: () => OpenMono.Utils.ModelReasoningProfile.Resolve(
                    context.Session.Model,
                    context.Config.Capabilities.Get(def.Endpoint, context.Session.Model)
                        ?? context.Config.Llm.ServerReasoning));

        var clamped = false;
        var result = await settings.ApplyBackendModelAsync(
            name,
            def.DefaultModel,
            resolveWindow: async c =>
            {
                var resolver = OpenMono.Utils.ContextResolver.Shared;
                resolver.Invalidate(def.Endpoint, context.Session.Model);
                return await resolver.ResolveForSessionAsync(
                    context.Session, registry, context.Config, c);
            },
            fallbackContextSize: () => context.Config.Llm.ContextSize,
            estimateForward: () => OpenMono.Utils.TokenEstimate.EstimatePayload(context.Session.Messages),
            clampThinking: async c => clamped = await settings.ClampThinkingToCapabilitiesAsync(c),
            ct);

        // The model list is per-backend: re-seed the catalog now so the next
        // /model menu (and the inline suggestion overlay) offers the new
        // backend's models, not the previous backend's.
        ModelCatalog.Set([context.Session.Model ?? ""]);
        _ = ModelCatalog.RefreshAsync(def.Endpoint, apiKey, fallback: [context.Session.Model ?? ""]);

        context.Renderer.WriteInfo($"Switched to backend '{name}': {def.Endpoint}");
        context.Renderer.WriteInfo($"  Model: {context.Session.Model ?? "(default)"}");
        if (result is { PendingShrink: true })
            context.Renderer.WriteInfo(
                $"Context window is now {result.NewWindow} tokens; the conversation will be " +
                "checkpointed or compacted before the next request.");
        if (clamped)
            context.Renderer.WriteInfo(
                $"Thinking level adjusted to '{context.Session.Meta.ThinkingLevel}' for '{context.Session.Model}'.");
        context.Renderer.WriteInfo("  Takes effect on your next message.");
    }

    private async Task<string> PromptForKeyAsync(CommandContext context, string name, CancellationToken ct, string? prompt = null)
    {
        prompt ??= $"API key for backend '{name}':";
        if (context.Renderer is AnsiTuiRenderer tui)
        {
            var secret = await tui.AskSecretAsync(prompt, ct);
            if (secret is null) return "";
            var value = new string(secret);
            Array.Clear(secret, 0, secret.Length);
            return value;
        }

        context.Renderer.WriteWarning("Terminal mode: API key will be visible in the terminal. " +
            "Consider using /models in TUI mode or the ACP API for secure key entry.");
        var key = await context.Renderer.AskUserAsync(prompt, ct);
        return key;
    }
}

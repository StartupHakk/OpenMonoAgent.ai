using System.Collections.Generic;
using System.Linq;
using OpenMono.Llm;
using OpenMono.Rendering;
using OpenMono.Tools;

namespace OpenMono.Commands;

/// <summary>
/// Lists configured inference backends and switches the active backend for the current
/// session. The selected backend's endpoint + model become the target for all subsequent
/// turns. Backends added or edited here are saved through the same writer as
/// <c>openmono config backends add/set</c> (backends.json; keys in backend-secrets.json,
/// 0600). Keys are only ever read from masked prompts — never argv, logs or the transcript.
///
///   /models                 - interactive menu (TUI: numbered keys; terminal: numbered prompt)
///   /models list            - non-interactive listing of all backends
///   /models add             - wizard: add a backend and save it
///   /models add NAME endpoint [--model=NAME] [--nickname=NAME] [--web-gateway=URL]
///   /models edit NAME       - wizard: edit a saved backend
///   /models remove NAME     - delete a saved backend and its keys
///   /models set NAME        - switch to NAME (prompts for key if none stored)
///   /models gateway NAME URL|none - set or clear (and save) the web gateway used while NAME is active
///   /models default NAME    - switch to NAME and save it as the default for new sessions
///   /models NAME            - same as set
///
/// Inside an agent container backends.json is read-only: add/edit/remove/gateway refuse
/// with the host command, switching still works (session only), and "default" switches
/// and prints the host command that saves it (see <see cref="IBackendPreferenceWriter"/>).
/// </summary>
public sealed class ModelsCommand : ICommand
{
    public string Name => "models";
    public string Description => "List backends, add/remove, or switch the active inference backend";
    public CommandType Type => CommandType.Local;

    public async Task ExecuteAsync(string[] args, CommandContext context, CancellationToken ct)
    {
        var registry = context.BackendRegistry;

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

        if (sub is "add" or "edit" or "gateway" or "remove" && BackendWriteGuard.ReadOnly)
        {
            context.Renderer.WriteError(BackendWriteGuard.Message(HostCommandFor(sub, rest)));
            return;
        }

        switch (sub)
        {
            case "list":
                await ShowListAsync(context, registry, ct);
                return;

            case "default":
            {
                if (string.IsNullOrEmpty(rest))
                {
                    context.Renderer.WriteWarning("Usage: /models default NAME");
                    return;
                }
                var target = registry.Resolve(rest);
                if (target is null)
                {
                    context.Renderer.WriteWarning($"Unknown backend '{rest}'. Use /models list to see available backends.");
                    return;
                }
                await SwitchBackendAsync(context, registry, target.Name, ct, defaultHint: false);
                var saved = BackendPreferenceWriters.For(context.Config.DataDirectory).SaveDefault(target.Name);
                if (saved.Saved)
                {
                    try { registry.SetDefault(target.Name, null); } catch (KeyNotFoundException) { }
                    context.Renderer.WriteInfo(saved.Message);
                }
                else
                    context.Renderer.WriteWarning(saved.Message);
                return;
            }

            case "add":
                await AddBackendAsync(context, registry, rest, ct);
                return;

            case "edit":
                await RunEditWizardAsync(context, registry, rest, ct);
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
                RemoveBackend(context, registry, rest);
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
                    "Usage: /models | /models list | /models add [NAME endpoint] | /models edit NAME | " +
                    "/models remove NAME | /models set NAME | /models default NAME | /models gateway NAME URL|none");
                return;
        }
    }

    private async Task ShowListAsync(CommandContext context, BackendRegistry registry, CancellationToken ct)
    {
        var backends = registry.All;
        if (backends.Count == 0)
        {
            context.Renderer.WriteWarning("No backends configured. Use /models add to add one.");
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
            context.Renderer.WriteWarning("No backends configured. Use /models add to add one.");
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
            await RunAddWizardAsync(context, registry, ct);
            return;
        }

        var name = parts[0];
        var endpoint = parts.Length > 1 ? parts[1] : "";

        if (string.IsNullOrEmpty(endpoint))
        {
            context.Renderer.WriteWarning("Usage: /models add NAME endpoint [--model=NAME]  (or just /models add for the wizard)");
            return;
        }

        if (ValidateNewName(registry, name) is { } nameError)
        {
            context.Renderer.WriteWarning(nameError);
            return;
        }
        if (!IsHttpUrl(endpoint))
        {
            context.Renderer.WriteWarning("The endpoint must be an absolute http(s) URL.");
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

        var spec = new NewBackend(name, endpoint, NullIfEmpty(defaultModel), NullIfEmpty(nickname), IsLoopback(endpoint), webGateway);
        using var scope = context.Renderer.BeginCancellablePrompts();
        try
        {
            if (!spec.IsLocal)
            {
                var key = await AskKeyAsync(context, $"API key for backend '{name}' (Enter = none):", ct);
                if (key is null) { Cancelled(context); return; }
                spec.Key = key;
            }
            if (webGateway is not null)
            {
                var gwKey = await AskKeyAsync(context, $"Web gateway key for '{name}' (Enter = use the backend key):", ct);
                if (gwKey is null) { Cancelled(context); return; }
                spec.WebGatewayKey = gwKey;
            }
        }
        catch (PromptCancelledException) { Cancelled(context); return; }

        SaveNewBackend(context, registry, spec);
    }

    // ── wizards ──────────────────────────────────────────────────────────────

    /// <summary>A backend collected by /models add; keys stay in memory until saved.</summary>
    private sealed record NewBackend(string Name, string Endpoint, string? Model, string? Nickname,
        bool IsLocal, string? WebGateway)
    {
        public string? Key { get; set; }
        public string? WebGatewayKey { get; set; }
    }

    private static string BackendsFile(CommandContext context)
        => OpenMono.Config.ConfigPaths.Backends(context.Config.DataDirectory);

    /// <summary>
    /// "/models add" with no arguments: name → endpoint → API key (masked) → default model →
    /// nickname → web gateway → gateway key (masked) → confirm. Nothing is written until the
    /// final confirmation; a single Ctrl+C (or Esc on a masked prompt) at any step abandons
    /// the add and returns to the TUI.
    /// </summary>
    internal async Task RunAddWizardAsync(CommandContext context, BackendRegistry registry, CancellationToken ct)
    {
        var r = context.Renderer;
        if (!r.Interactive)
        {
            r.WriteWarning("The /models add wizard needs the interactive TUI. Use " +
                           "/models add NAME endpoint, or: openmono config backends add NAME --endpoint URL --key-stdin");
            return;
        }

        using var scope = r.BeginCancellablePrompts();
        try
        {
            r.WriteInfo("Add a backend — press Ctrl+C at any step to cancel; nothing is saved until you confirm.");

            var name = await AskValidatedAsync(context, "Backend name", ValidateNewName(registry), ct);
            if (name is null) { Cancelled(context); return; }

            var endpoint = await AskValidatedAsync(context, "Endpoint URL (e.g. http://host:8080/v1)",
                v => IsHttpUrl(v) ? null : "The endpoint must be an absolute http(s) URL.", ct);
            if (endpoint is null) { Cancelled(context); return; }
            var isLocal = IsLoopback(endpoint);

            var key = await AskKeyAsync(context,
                $"API key for '{name}' (Enter = {(isLocal ? "none, local server" : "none")}):", ct);
            if (key is null) { Cancelled(context); return; }

            ct.ThrowIfCancellationRequested();
            var model = (await r.AskUserAsync("Default model (Enter = none; the server's own default)", ct)).Trim();
            ct.ThrowIfCancellationRequested();
            var nickname = (await r.AskUserAsync("Nickname shown in menus (Enter = none)", ct)).Trim();

            string? gateway = null;
            var gatewayAnswer = await AskValidatedAsync(context, "Web gateway URL (Enter = none)",
                v => v.Length == 0 || WebGatewayUrl.TryNormalize(v, out _) ? null
                    : "The web gateway must be an absolute http(s) URL.", ct, allowEmpty: true);
            if (gatewayAnswer is null) { Cancelled(context); return; }
            if (gatewayAnswer.Length > 0) WebGatewayUrl.TryNormalize(gatewayAnswer, out gateway);

            string gwKey = "";
            if (gateway is not null)
            {
                var k = await AskKeyAsync(context, $"Web gateway key for '{name}' (Enter = use the backend key):", ct);
                if (k is null) { Cancelled(context); return; }
                gwKey = k;
            }

            var spec = new NewBackend(name, endpoint, NullIfEmpty(model), NullIfEmpty(nickname), isLocal, gateway)
            {
                Key = key,
                WebGatewayKey = gwKey,
            };

            r.WriteInfo($"  name:        {name}{(spec.Nickname is null ? "" : $"  (\"{spec.Nickname}\")")}");
            r.WriteInfo($"  endpoint:    {endpoint}{(isLocal ? "  (local)" : "")}");
            r.WriteInfo($"  model:       {spec.Model ?? "(server default)"}");
            r.WriteInfo($"  API key:     {(key.Length > 0 ? "set" : "none")}");
            if (gateway is not null)
                r.WriteInfo($"  web gateway: {gateway}{(gwKey.Length > 0 ? "  (gateway key set)" : "")}");
            if (!await ConfirmAsync(context, $"Save backend '{name}'? [Y/n]", ct)) { Cancelled(context); return; }

            SaveNewBackend(context, registry, spec);
        }
        catch (PromptCancelledException) { Cancelled(context); }
    }

    /// <summary>
    /// "/models edit NAME": walks the saved fields of a backend (Enter keeps each one) and
    /// saves only what changed, through the same writer as <c>config backends set</c>.
    /// A single Ctrl+C at any step abandons the edit; nothing is written.
    /// </summary>
    internal async Task RunEditWizardAsync(CommandContext context, BackendRegistry registry, string rest, CancellationToken ct)
    {
        var r = context.Renderer;
        if (string.IsNullOrWhiteSpace(rest))
        {
            r.WriteWarning("Usage: /models edit NAME");
            return;
        }
        if (!r.Interactive)
        {
            r.WriteWarning("The /models edit wizard needs the interactive TUI. Use: openmono config backends set NAME ...");
            return;
        }
        var current = registry.Resolve(rest.Trim());
        var file = BackendsFile(context);
        if (current is null || !BackendConfigWriter.Exists(file, current.Name))
        {
            r.WriteWarning(current is null
                ? $"Unknown backend '{rest.Trim()}'."
                : NotSavedMessage(current.Name));
            return;
        }
        var name = current.Name;

        using var scope = r.BeginCancellablePrompts();
        try
        {
            r.WriteInfo($"Edit backend '{name}' — Enter keeps a value, '-' clears it; Ctrl+C cancels without saving.");
            var edit = new BackendConfigWriter.Edit();
            var changes = new List<string>();

            var endpoint = await AskValidatedAsync(context, $"Endpoint [{current.Endpoint}]",
                v => v.Length == 0 || IsHttpUrl(v) ? null : "The endpoint must be an absolute http(s) URL.", ct, allowEmpty: true);
            if (endpoint is null) { Cancelled(context); return; }
            if (endpoint.Length > 0 && endpoint != current.Endpoint) { edit.Endpoint = endpoint; changes.Add("endpoint"); }

            ct.ThrowIfCancellationRequested();
            var model = (await r.AskUserAsync($"Default model [{current.DefaultModel ?? "none"}]", ct)).Trim();
            if (model == "-" && current.DefaultModel is not null) { edit.Model = ""; changes.Add("model (cleared)"); }
            else if (model.Length > 0 && model != "-" && model != current.DefaultModel) { edit.Model = model; changes.Add("model"); }

            ct.ThrowIfCancellationRequested();
            var nick = (await r.AskUserAsync($"Nickname [{current.Nickname ?? "none"}]", ct)).Trim();
            if (nick == "-" && current.Nickname is not null) { edit.Nickname = ""; changes.Add("nickname (cleared)"); }
            else if (nick.Length > 0 && nick != "-" && nick != current.Nickname) { edit.Nickname = nick; changes.Add("nickname"); }

            var key = await AskKeyAsync(context,
                $"API key [{(registry.HasKey(name) ? "set" : "none")}] (Enter = keep, '-' = remove):", ct);
            if (key is null) { Cancelled(context); return; }
            if (key == "-") { edit.Key = ""; changes.Add("API key (removed)"); }
            else if (key.Length > 0) { edit.Key = key; changes.Add("API key"); }

            var gwAnswer = await AskValidatedAsync(context, $"Web gateway [{current.WebGateway ?? "none"}] (none = clear)",
                v => v.Length == 0 || WebGatewayUrl.TryNormalize(v, out _) ? null
                    : "The web gateway must be an absolute http(s) URL (or none).", ct, allowEmpty: true);
            if (gwAnswer is null) { Cancelled(context); return; }
            var gateway = current.WebGateway;
            if (gwAnswer.Length > 0)
            {
                WebGatewayUrl.TryNormalize(gwAnswer, out var g);
                if (g != current.WebGateway)
                {
                    edit.WebGateway = g ?? "";
                    changes.Add(g is null ? "web gateway (cleared)" : "web gateway");
                    if (g is null) edit.WebGatewayKey = "";
                }
                gateway = g;
            }
            if (gateway is not null)
            {
                var gk = await AskKeyAsync(context,
                    $"Web gateway key [{(registry.HasWebGatewayKey(name) ? "set" : "none")}] (Enter = keep, '-' = remove):", ct);
                if (gk is null) { Cancelled(context); return; }
                if (gk == "-") { edit.WebGatewayKey = ""; changes.Add("gateway key (removed)"); }
                else if (gk.Length > 0) { edit.WebGatewayKey = gk; changes.Add("gateway key"); }
            }

            if (edit.IsEmpty)
            {
                r.WriteInfo("No changes — nothing saved.");
                return;
            }
            r.WriteInfo($"  changes: {string.Join(", ", changes)}");
            if (!await ConfirmAsync(context, $"Save changes to '{name}'? [Y/n]", ct)) { Cancelled(context); return; }

            if (!BackendConfigWriter.Update(file, name, edit))
            {
                r.WriteWarning($"'{name}' is no longer in {file}; nothing saved.");
                return;
            }

            registry.Add(current with
            {
                Endpoint = edit.Endpoint ?? current.Endpoint,
                DefaultModel = edit.Model is null ? current.DefaultModel : NullIfEmpty(edit.Model),
                Nickname = edit.Nickname is null ? current.Nickname : NullIfEmpty(edit.Nickname),
                WebGateway = edit.WebGateway is null ? current.WebGateway : NullIfEmpty(edit.WebGateway),
                IsLocal = edit.Endpoint is null ? current.IsLocal : IsLoopback(edit.Endpoint),
            });
            if (edit.Key is { Length: 0 }) registry.RemoveKey(name);
            else if (edit.Key is not null) registry.SetKey(name, edit.Key);
            if (edit.WebGatewayKey is not null) registry.SetWebGatewayKey(name, NullIfEmpty(edit.WebGatewayKey));
            if (edit.WebGateway is not null) GatewayCapabilities.ResetCache();
            context.LlmClientPool?.Invalidate(name);
            r.WriteInfo($"Backend '{name}' updated ({string.Join(", ", changes)}) and saved to {file}.");
        }
        catch (PromptCancelledException) { Cancelled(context); }
    }

    /// <summary>Persists a new backend (same writer as the CLI), then applies it to the
    /// running registry. Disk first: if the write fails nothing changes in memory.</summary>
    private static void SaveNewBackend(CommandContext context, BackendRegistry registry, NewBackend spec)
    {
        var file = BackendsFile(context);
        try
        {
            BackendConfigWriter.Add(file, spec.Name, spec.Endpoint, spec.Model, spec.Nickname,
                "openai-compat", spec.IsLocal, NullIfEmpty(spec.Key),
                spec.WebGateway, NullIfEmpty(spec.WebGatewayKey));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            context.Renderer.WriteError($"Could not save backend '{spec.Name}': {ex.GetType().Name}. Nothing was changed.");
            return;
        }

        registry.Add(new BackendDefinition
        {
            Name = spec.Name,
            Endpoint = spec.Endpoint,
            DefaultModel = spec.Model,
            Nickname = spec.Nickname,
            IsLocal = spec.IsLocal,
            WebGateway = spec.WebGateway,
        });
        if (!string.IsNullOrEmpty(spec.Key)) registry.SetKey(spec.Name, spec.Key);
        if (!string.IsNullOrEmpty(spec.WebGatewayKey)) registry.SetWebGatewayKey(spec.Name, spec.WebGatewayKey);
        if (spec.WebGateway is not null) GatewayCapabilities.ResetCache();
        context.LlmClientPool?.Invalidate(spec.Name);

        var r = context.Renderer;
        r.WriteInfo($"Backend '{spec.Name}' added: {spec.Endpoint}  (saved to {file}" +
                    $"{(string.IsNullOrEmpty(spec.Key) ? "" : "; key in backend-secrets.json")})");
        r.WriteInfo($"Default model: {spec.Model ?? "(none)"}");
        if (spec.WebGateway is not null)
            r.WriteInfo($"Web gateway: {spec.WebGateway}");
        r.WriteInfo($"Switch with: /models set {spec.Name}");
    }

    private static void Cancelled(CommandContext context)
        => context.Renderer.WriteInfo("Cancelled — nothing saved.");

    private static Func<string, string?> ValidateNewName(BackendRegistry registry)
        => v => ValidateNewName(registry, v);

    private static string? ValidateNewName(BackendRegistry registry, string name)
    {
        if (name.Length == 0) return "A backend name is required.";
        if (name.Any(char.IsWhiteSpace)) return "Backend names cannot contain spaces.";
        if (WebGatewayUrl.IsReservedName(name)) return $"Backend name must not end with '{BackendSecretsFile.WebGatewaySuffix}'.";
        if (registry.Has(name)) return $"Backend '{name}' already exists. Use /models edit {name} to change it.";
        return null;
    }

    /// <summary>Asks until <paramref name="validate"/> passes (null = ok). Three bad answers
    /// in a row end the wizard (returns null) rather than looping forever.</summary>
    private static async Task<string?> AskValidatedAsync(CommandContext context, string question,
        Func<string, string?> validate, CancellationToken ct, bool allowEmpty = false)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var answer = (await context.Renderer.AskUserAsync(question, ct)).Trim();
            if (answer.Length == 0 && allowEmpty) return answer;
            var error = validate(answer);
            if (error is null) return answer;
            context.Renderer.WriteWarning(error);
        }
        return null;
    }

    private static async Task<bool> ConfirmAsync(CommandContext context, string question, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var a = (await context.Renderer.AskUserAsync(question, ct)).Trim();
        return a.Length == 0 || a.StartsWith("y", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Masked key prompt. "" = none; null = cancelled (Esc). Never echoed or
    /// written to the transcript. Without a masking TUI the wizard refuses to read keys.</summary>
    private static async Task<string?> AskKeyAsync(CommandContext context, string prompt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!context.Renderer.Interactive)
        {
            context.Renderer.WriteWarning("Keys can only be entered in the TUI's masked prompt; skipped. " +
                                          "Use: openmono config backends set-key NAME --key-stdin");
            return "";
        }
        var secret = await context.Renderer.AskSecretAsync(prompt, ct);
        if (secret is null) return null;
        try { return new string(secret).Trim(); }
        finally { Array.Clear(secret); }
    }

    private static bool IsHttpUrl(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    internal static bool IsLoopback(string endpoint)
        => Uri.TryCreate(endpoint, UriKind.Absolute, out var u)
           && (u.IsLoopback || string.Equals(u.Host, "localhost", StringComparison.OrdinalIgnoreCase));

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>
    /// "/models gateway NAME URL|none": sets or clears the web gateway used while NAME is the
    /// active backend. Same validation and key naming as the CLI and the ACP API; the key is
    /// asked for with a masked prompt and never shown. Saved through the same writer as
    /// <c>openmono config backends set --web-gateway</c>; only saved backends can change.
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
        var file = BackendsFile(context);
        if (!BackendConfigWriter.Exists(file, resolved.Name))
        {
            context.Renderer.WriteWarning(NotSavedMessage(resolved.Name));
            return;
        }

        // The gateway key is asked before anything is written; a single Ctrl+C (or Esc)
        // abandons the change. Enter keeps the stored gateway key (or none: the backend key).
        string? gwKey = null;
        if (url is not null)
        {
            using var scope = context.Renderer.BeginCancellablePrompts();
            try
            {
                var k = await AskKeyAsync(context, $"Web gateway key for '{resolved.Name}' (Enter = keep / use the backend key):", ct);
                if (k is null) { Cancelled(context); return; }
                if (k.Length > 0) gwKey = k;
            }
            catch (PromptCancelledException) { Cancelled(context); return; }
        }

        // Disk first (same writer as `openmono config backends set --web-gateway`), then memory.
        try
        {
            BackendConfigWriter.SetWebGateway(file, resolved.Name, url ?? "", url is null ? "" : gwKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            context.Renderer.WriteError($"Could not save to {file}: {ex.Message}");
            return;
        }
        registry.Add(resolved with { WebGateway = url });
        if (url is null) registry.SetWebGatewayKey(resolved.Name, null);
        else if (gwKey is not null) registry.SetWebGatewayKey(resolved.Name, gwKey);
        GatewayCapabilities.ResetCache();
        context.Renderer.WriteInfo(url is null
            ? $"Web gateway cleared for '{resolved.Name}' (web tools use the global gateway); saved to {file}."
            : $"Web gateway for '{resolved.Name}': {url}{(gwKey is null ? "" : " (gateway key set)")}; saved to {file}.");
    }

    /// <summary>
    /// "/models remove NAME": deletes the saved entry and its keys through the same writer
    /// as `openmono config backends remove`, then drops it from the running registry.
    /// Backends that come from settings or the environment are not removable here (they
    /// would come back on the next start).
    /// </summary>
    private static void RemoveBackend(CommandContext context, BackendRegistry registry, string name)
    {
        var r = context.Renderer;
        if (!registry.Has(name))
        {
            r.WriteWarning($"Unknown backend '{name}'.");
            return;
        }
        if (name.Equals(BackendRegistry.DefaultBackendName, StringComparison.OrdinalIgnoreCase)
            && registry.DefaultName.Equals(BackendRegistry.DefaultBackendName, StringComparison.OrdinalIgnoreCase))
        {
            r.WriteWarning("The 'default' backend (from llm.endpoint) cannot be removed while it is the default; " +
                           "move the default first: openmono config backends set-default <name>");
            return;
        }
        // The default backend carries the default model's connection; with others present, move
        // the default first (same rule as `openmono config backends remove`).
        if (registry.DefaultName.Equals(registry.Get(name)?.Name ?? name, StringComparison.OrdinalIgnoreCase)
            && registry.All.Count > 1)
        {
            r.WriteWarning($"'{name}' is the default backend; move the default first: " +
                           "openmono config backends set-default <name>");
            return;
        }
        var file = BackendsFile(context);
        if (!BackendConfigWriter.Exists(file, name))
        {
            r.WriteWarning(NotSavedMessage(name));
            return;
        }
        string? keyWarning;
        try
        {
            if (!BackendConfigWriter.Remove(file, name, out keyWarning))
            {
                r.WriteWarning($"'{name}' is no longer in {file}; nothing removed.");
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            r.WriteError($"Could not save to {file}: {ex.Message}");
            return;
        }
        registry.Remove(name);
        context.LlmClientPool?.Invalidate(name);
        r.WriteInfo($"Backend '{name}' removed from {file}.");
        if (keyWarning is not null) r.WriteWarning(keyWarning);
    }

    private static string NotSavedMessage(string name)
        => $"'{name}' is not a saved backend (it comes from settings or the environment); " +
           "add it with /models add to manage it here.";

    /// <summary>The host command for a /models write refused inside the agent container.</summary>
    internal static string HostCommandFor(string sub, string rest)
    {
        var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var name = words.Length > 0 ? words[0] : null;
        switch (sub)
        {
            case "add":
                var model = words.FirstOrDefault(w => w.StartsWith("--model=", StringComparison.Ordinal))?["--model=".Length..];
                var endpoint = words.Length > 1 && !words[1].StartsWith("--", StringComparison.Ordinal) ? words[1] : null;
                return BackendHostCommands.Add(name, endpoint, model, withKey: endpoint is not null && !endpoint.Contains("localhost") && !endpoint.Contains("127.0.0.1"));
            case "remove":
                return BackendHostCommands.Remove(rest.Length > 0 ? rest : null);
            case "gateway":
                var url = words.Length > 1 ? words[1] : "<url|none>";
                return BackendHostCommands.Set(name, $"--web-gateway {BackendHostCommands.Q(url)}");
            default:
                return BackendHostCommands.Set(name, "[--endpoint <url>] [--model <model>] [--key-stdin]");
        }
    }

    private async Task SwitchBackendAsync(CommandContext context, BackendRegistry registry, string name, CancellationToken ct, bool defaultHint = true)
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
        // The switch is this session's (memory + session file). Inside the agent container
        // the default for new sessions can only be saved on the host: say how.
        if (defaultHint && BackendWriteGuard.ReadOnly
            && !string.Equals(name, registry.DefaultName, StringComparison.OrdinalIgnoreCase))
            context.Renderer.WriteInfo(
                "  " + BackendPreferenceWriters.For(context.Config.DataDirectory).SaveDefault(name).Message);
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

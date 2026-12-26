using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenMono.Acp;
using OpenMono.Cli.Git;
using OpenMono.Commands;
using OpenMono.Config;
using OpenMono.History;
using OpenMono.Hooks;
using OpenMono.Llm;
using OpenMono.Lsp;
using OpenMono.Mcp;
using OpenMono.Memory;
using OpenMono.Permissions;
using OpenMono.Playbooks;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;
using OpenMono.Utils;

string? endpoint = null, model = null, workdir = null, configPath = null;
var verbose = false;
var showDetail = false;
bool? useTui = null;
var noAcp = false;
int? acpPort = null;
var acpOnly = false;
var trustWorkspace = false;
string? headlessPrompt = null;
var headlessAutoApprove = false;

if (EnvFlag_Truthy(Environment.GetEnvironmentVariable("OPENMONO_ACP_ONLY")))
    acpOnly = true;

// Top-level `config` subcommand — non-interactive, edits settings/backends and exits.
if (args.Length > 0 && args[0].Equals("config", StringComparison.OrdinalIgnoreCase))
{
    var (output, exitCode) = ConfigCommand.Run(args[1..]);
    Console.WriteLine(output);
    return exitCode;
}

// Top-level `mcp-check` subcommand — connect the configured MCP servers, list their
// tools, and exit. Non-interactive; OAuth sign-in runs here too.
if (args.Length > 0 && args[0].Equals("mcp-check", StringComparison.OrdinalIgnoreCase))
{
    var (output, exitCode) = await McpCheckCommand.RunAsync(args[1..]);
    Console.WriteLine(output);
    return exitCode;
}

for (var i = 0; i < args.Length; i++)
{
    var arg = args[i];
    var next = i + 1 < args.Length ? args[i + 1] : null;

    switch (arg)
    {
        case "--endpoint" when next is not null: endpoint = next; i++; break;
        case "--model" when next is not null: model = next; i++; break;
        case "-p" or "--prompt" when next is not null: headlessPrompt = next; i++; break;
        case "--yes" or "-y": headlessAutoApprove = true; break;
        case "--workdir" when next is not null: workdir = next; i++; break;
        case "--config" when next is not null: configPath = next; i++; break;
        case "--verbose" or "-v": verbose = true; break;
        case "--detail": showDetail = true; break;
        case "--tui": useTui = true; break;
        case "--classic": useTui = false; break;
        case "--no-acp": noAcp = true; break;
        case "--trust-workspace": trustWorkspace = true; break;
        case "--acp-port" when next is not null && int.TryParse(next, out var p): acpPort = p; i++; break;
        case "--acp-only":
            {
                var (val, consumed) = AcpOnlyArg.Parse(next);
                acpOnly = val;
                if (consumed) i++;
                break;
            }
        case "--help" or "-h":
            Console.WriteLine("OpenMono.ai — Local Coding Agent");
            Console.WriteLine();
            Console.WriteLine("Usage: openmono [options]");
            Console.WriteLine();
            Console.WriteLine("Options:");
            Console.WriteLine("  --endpoint <url>   LLM server endpoint (default: http://localhost:7474)");
            Console.WriteLine("  --model <name>     Model name (default: auto-detected from server via /props)");
            Console.WriteLine("  -p, --prompt <text>  Headless one-shot: run a single turn with <text> as the prompt,");
            Console.WriteLine("                       print the reply to stdout, save the session and exit. Use \"-\" to read the");
            Console.WriteLine("                       prompt from stdin. Diagnostics go to stderr; permission prompts are denied");
            Console.WriteLine("                       (pre-approve tools in settings.json). Exit 0 ok, 1 error, 130 cancelled.");
            Console.WriteLine("  --yes, -y         With -p: auto-approve write/MCP tools for the run (no permission prompts).");
            Console.WriteLine("                       Use only for trusted automations you control.");
            Console.WriteLine("  --workdir <path>   Working directory (default: current directory)");
            Console.WriteLine("  --config <path>    Path to settings.json override");
            Console.WriteLine("  --verbose, -v      Show LLM request/response debug info");
            Console.WriteLine("  --detail           Show the right-hand detail panel in the TUI");
            Console.WriteLine("  --tui              Force full-screen TUI mode (default for interactive)");
            Console.WriteLine("  --classic          Force classic scrolling terminal mode");
            Console.WriteLine("  --no-acp           Force-disable the ACP agent server (overrides config)");
            Console.WriteLine("  --trust-workspace  Apply this workspace's project settings that run commands or redirect");
            Console.WriteLine("                     traffic (MCP servers, hooks, endpoints, allow rules) for this run without");
            Console.WriteLine("                     asking. Also OPENMONO_TRUST_WORKSPACE=1. Nothing is saved.");
            Console.WriteLine("  --acp-port <n>     ACP server port (default: 7475 or acpServer.Port in config)");
            Console.WriteLine("  --acp-only [bool]  Run the ACP server only — no TUI. Bare or `--acp-only true` forces");
            Console.WriteLine("                     it on (container default); `--acp-only false` runs the interactive TUI.");
            Console.WriteLine("                     Without the flag, ACP stays off unless acpServer.enabled = true in config.");
            Console.WriteLine("  --help, -h         Show this help message");
            Console.WriteLine("  --version          Show version");
            Console.WriteLine();
            Console.WriteLine("Subcommands:");
            Console.WriteLine("  config get [key]   Read settings.json (or a dotted key)");
            Console.WriteLine("  config set k v     Set a settings.json key (e.g. llm.endpoint)");
            Console.WriteLine("  config context     Show/set when the agent checkpoints and compacts");
            Console.WriteLine("  config backends    Manage inference backends (list/add/remove/set-key)");
            Console.WriteLine();
            Console.WriteLine("Slash commands (type / inside the REPL, or use Ctrl+P):");
            Console.WriteLine("  /help              List all commands");
            Console.WriteLine("  /status            Current session info (turns, tokens, model)");
            Console.WriteLine("  /stats             Token usage and tool analytics");
            Console.WriteLine("  /compact           Summarize history to free context space");
            Console.WriteLine("  /clear             Wipe conversation and start fresh");
            Console.WriteLine("  /retry             Resend the last message");
            Console.WriteLine("  /undo [n]          Revert last n file modification(s)");
            Console.WriteLine("  /checkpoint        Checkpoint conversation to free context");
            Console.WriteLine("  /think             Toggle step-by-step reasoning mode");
            Console.WriteLine("  /mode              Toggle between Plan mode (read-only) and Build mode (write)");
            Console.WriteLine("  /prompt            Override the system prompt or Plan-mode prompt (global/project)");
            Console.WriteLine("  /init              Auto-generate OPENMONO.md from project");
            Console.WriteLine("  /resume [id]       Restore a previous session");
            Console.WriteLine("  /export            Export conversation (markdown/json/html)");
            Console.WriteLine("  /debug             Toggle verbose debug output");
            Console.WriteLine("  /quit              Exit OpenMono");
            Console.WriteLine();
            Console.WriteLine("Keyboard shortcuts:");
            Console.WriteLine("  Ctrl+C             Clear input / clear context (empty input) / cancel turn");
            Console.WriteLine("  Ctrl+C Ctrl+C      Exit");
            Console.WriteLine("  Ctrl+U             Kill current input line");
            Console.WriteLine("  Ctrl+W             Delete last word");
            Console.WriteLine("  Up / Down          Navigate input history");
            Console.WriteLine("  Tab                Autocomplete slash command");
            Console.WriteLine("  PgUp / PgDn        Scroll conversation");
            return 0;
        case "--version":
            Console.WriteLine("OpenMono.ai v1.11.0");
            return 0;
    }
}

await RunAgentAsync(endpoint, model, workdir, configPath, verbose, showDetail, useTui, noAcp, acpPort, acpOnly, trustWorkspace, headlessPrompt, headlessAutoApprove);
return 0;

static bool EnvFlag_Truthy(string? v) =>
    v is not null && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));

static async Task RunAgentAsync(string? endpoint, string? model, string? workdir, string? configPath, bool verbose = false, bool showDetail = false, bool? useTui = null, bool noAcp = false, int? acpPort = null, bool acpOnly = false, bool trustWorkspace = false, string? headlessPrompt = null, bool headlessAutoApprove = false)
{

    // Headless (-p/--prompt): one turn, no prompts, stdout = reply. The TUI is never
    // enabled and the renderer routes every diagnostic to stderr.
    var headless = !string.IsNullOrWhiteSpace(headlessPrompt);
    IRenderer renderer = headless ? new HeadlessRenderer() : new TerminalRenderer();
    // Container mode (launcher sets OPENMONO_HOST_WORKSPACE): the container's own
    // loopback isn't the host, so outbound calls to localhost endpoints are redirected
    // to the Docker host-gateway at the HTTP call sites. Stored config stays canonical
    // so host-mounted settings/backends files never see the alias.
    var hostWorkspace = Environment.GetEnvironmentVariable("OPENMONO_HOST_WORKSPACE");
    if (!string.IsNullOrWhiteSpace(hostWorkspace))
        LoopbackAlias.Set("host.docker.internal");
    // Move a plaintext llm.api_key out of settings.json into backend-secrets.json
    // (idempotent; backs settings.json up first). ConfigLoader reads it from there.
    // Host only: inside an agent container these files are read-only.
    if (!ConfigStore.InAgentContainer())
    DefaultKeyMigration.Run(
        Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR") is { Length: > 0 } dataDirEnv
            ? dataDirEnv
            : new AppConfig().DataDirectory,
        msg => renderer.WriteWarning(msg));
    // Bring an older install to the unified backend layout (idempotent; backs up first).
    if (!ConfigStore.InAgentContainer())
    UnifiedConfigMigration.Run(
        Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR") is { Length: > 0 } migrationDirEnv
            ? migrationDirEnv
            : new AppConfig().DataDirectory,
        warn: msg => renderer.WriteWarning(msg));
    // Move git profiles and context thresholds from settings.json to preferences.json
    // (host only: a no-op inside an agent container, where settings.json is read-only).
    UserPreferences.MigrateFromSettings(
        Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR") is { Length: > 0 } prefsDirEnv
            ? prefsDirEnv
            : new AppConfig().DataDirectory,
        msg => renderer.WriteWarning(msg));
    var trustMode = trustWorkspace ? WorkspaceTrustMode.Trusted : WorkspaceTrustMode.Auto;
    if (WorkspaceTrust.EnvTrusts())
    {
        renderer.WriteWarning(WorkspaceTrust.EnvWarning);
        Log.Warn(WorkspaceTrust.EnvWarning);
    }
    var config = ConfigLoader.Load(workdir, configPath, warn: msg => renderer.WriteWarning(msg), trustMode: trustMode);
    if (ConfigLayout.ContainerMountWarning(config.DataDirectory) is { } mountWarning)
    {
        renderer.WriteWarning(mountWarning);
        Log.Warn(mountWarning);
    }
    // preferences.json is re-read at safe points when it changes (turn start, git reads).
    config.PreferencesReload = () => ConfigLoader.Load(workdir, configPath, warn: msg => renderer.WriteWarning(msg), trustMode: trustMode);
    // Workspace trust comes before anything that runs or connects (model probe, MCP init,
    // session-start hooks, warmup). Headless / ACP-only never waits: held fields stay ignored.
    {
        var gate = WorkspaceTrustGate.Resolve(
            config,
            mode => ConfigLoader.Load(workdir, configPath, warn: msg => renderer.WriteWarning(msg), trustMode: mode),
            interactive: !acpOnly && !headless && !Console.IsInputRedirected && !Console.IsOutputRedirected,
            Console.In, Console.Out,
            msg => renderer.WriteWarning(msg));
        if (gate.Cancelled)
        {
            renderer.WriteWarning("Cancelled: workspace not trusted.");
            Environment.ExitCode = 1;
            return;
        }
        config = gate.Config;
        // Settings reloads keep this run's decision ("run without" stays without).
        if (gate.Mode == WorkspaceTrustMode.Untrusted) trustMode = WorkspaceTrustMode.Untrusted;
        // Trusted at the prompt with a read-only store: keep it for this run's reloads.
        if (gate.Mode == WorkspaceTrustMode.Session) trustMode = WorkspaceTrustMode.Session;
    }
    if (endpoint is not null) config.Llm.Endpoint = endpoint;

    await TryDetectActualModelAsync(config, msg => renderer.WriteWarning(msg));
    if (model is not null) config.Llm.Model = model;

    // Seed the model catalog (used by /model and inline suggestions) with the active model, then
    // refresh the full list of backend-advertised models in the background so the UI stays responsive.
    if (!string.IsNullOrEmpty(config.Llm.Model))
        ModelCatalog.Set([config.Llm.Model]);
    _ = ModelCatalog.RefreshAsync(config.Llm.Endpoint, config.Llm.ApiKey);
    if (verbose) config.Verbose = true;
    if (showDetail) config.ShowDetail = true;
    renderer.Verbose = config.Verbose;

    Log.Initialize(config.DataDirectory);
    Log.Info($"Session starting — model={config.Llm.Model} endpoint={config.Llm.Endpoint} workdir={config.WorkingDirectory}");

    // Git auth profile: the session's own persisted choice (from a resumed session)
    // → OPENMONO_GIT_PROFILE → git.default → host pass-through. The env vars are
    // layered onto each Bash child at spawn time by GitAuthApplier.ApplyTo
    // (see /git for hot-swapping), not set process-globally.
    var sessionManager = new SessionManager(config);
    var session = SessionManager.CreateSession();
    try
    {
        var (gitProfileName, gitWarning) = GitProfileSelection.Resolve(config.Git, session);
        if (gitWarning is not null)
            renderer.WriteWarning(gitWarning);
        if (gitProfileName is not null)
        {
            session.Meta.GitProfileName = gitProfileName;
            session.Meta.GitProfileTouched = config.Git.SessionProfile is not null;
            Log.Info($"git auth: profile '{gitProfileName}' ({config.Git.Profiles[gitProfileName].Type})");
        }
    }
    catch (Exception ex)
    {
        renderer.WriteWarning($"git auth setup failed: {ex.Message} — continuing with host git credentials");
    }

    var reasoningProfile = OpenMono.Llm.ReasoningResolver.Profile(config, config.Llm.Endpoint, config.Llm.Model);
    var seeded = OpenMono.Utils.ModelReasoningProfile.SessionThinking(reasoningProfile, config.Llm.ReasoningEffort);
    session.Meta.ThinkingLevel = seeded.Level;
    session.Meta.ThinkingEnabled = seeded.Enabled;

    // Single mutation pipeline for every mutable session setting: clamps to
    // server-advertised capabilities, bumps the header revision, write-throughs
    // to disk. TUI slash-commands (and /model re-probe) mutate through it.
    session.Settings = OpenMono.Session.SessionSettings.Attach(
        session,
        "tui",
        persist: s => sessionManager.SaveAsync(s, CancellationToken.None),
        reasoningProfile: () => OpenMono.Llm.ReasoningResolver.Profile(config, config.Llm.Endpoint, session.Model ?? config.Llm.Model));
    var enableTui = !acpOnly && !headless && (useTui ?? (!Console.IsInputRedirected && !Console.IsOutputRedirected));
    AnsiTuiRenderer? ansiTui = null;
    AppDomain.CurrentDomain.UnhandledException += (_, _) => ansiTui?.SafeExit();
    if (enableTui)
    {
        ansiTui = new AnsiTuiRenderer(config, session, new ConsoleTerminal());
        ansiTui.Verbose = config.Verbose;
        renderer = ansiTui;
    }

    var permissions = new PermissionEngine(config, renderer, renderer);
    var memoryStore = new MemoryStore(config.DataDirectory);
    var hookRunner = new HookRunner(config, warn: msg => renderer.WriteWarning(msg));

    var providerRegistry = new ProviderRegistry();
    using var llm = providerRegistry.CreateClient(config);

    Action<string> debugCallback = msg => renderer.WriteDebug(msg);
    if (llm is OpenAiCompatClient openAiClient)
    {
        openAiClient.OnDebug = debugCallback;
        openAiClient.OnModelReported = m => config.Llm.Model = m;
    }
    if (llm is AnthropicClient anthropicClient) anthropicClient.OnDebug = debugCallback;

    // ── Backend (inference endpoint) registry + per-backend client pool ─────────
    // Backends are defined (persisted to backends.json without secrets) and their keys live
    // in-memory only. The interactive path uses a routing client that resolves the active
    // backend per LLM request; the ACP path resolves per turn via AcpTurnRunner.
    var backendRegistry = new BackendRegistry();
    OpenMono.Utils.ContextResolver.Shared.Registry = backendRegistry;
    var backendsFile = ConfigPaths.Backends(config.DataDirectory);
    backendRegistry.LoadFromFile(backendsFile);
    // NOTE: backends.json freshness is handled by BackendRegistry.ReloadIfChanged,
    // called from the ACP read handlers (GET /backends, /models).
    // A configured install has a real default backend in backends.json ("default" is then
    // only an alias for it, see BackendRegistry). Only when nothing is configured at all is
    // an in-memory entry built from the process-wide settings, so a bare agent still runs.
    var defaultIsTransient = !backendRegistry.Has(BackendRegistry.DefaultBackendName);
    if (defaultIsTransient)
    {
        backendRegistry.Add(new BackendDefinition
        {
            Name = BackendRegistry.DefaultBackendName,
            Endpoint = config.Llm.Endpoint,
            DefaultModel = config.Llm.Model,
            IsLocal = LoopbackAlias.IsLoopbackEndpoint(config.Llm.Endpoint),
        });
    }
    // Seed the process-wide API key into the registry so has_key probes (/models,
    // GET /api/v1/backends, the extension model menu) report the default backend as
    // keyed when the key comes from config/env rather than a runtime entry.
    var defaultBackendKey = backendRegistry.GetKey(BackendRegistry.DefaultBackendName)
        ?? config.Llm.ApiKey
        ?? Environment.GetEnvironmentVariable("OPENMONO_API_KEY");
    if (!string.IsNullOrWhiteSpace(defaultBackendKey))
        backendRegistry.SetKey(BackendRegistry.DefaultBackendName, defaultBackendKey!);
    // The global web gateway key ("@web_gateway") is loaded with backends.json; when that
    // file does not exist yet, read it straight from the secrets file.
    if (!backendRegistry.HasWebGatewayKey(null)
        && BackendSecretsFile.Load(BackendSecretsFile.PathFor(backendsFile))
            .TryGetValue(BackendSecretsFile.WebGatewayKeyName(null), out var globalGatewayKey))
        backendRegistry.SetWebGatewayKey(null, globalGatewayKey);
    foreach (var (providerName, ps) in config.Providers)
    {
        if (string.IsNullOrWhiteSpace(ps.Endpoint)) continue;
        if (!backendRegistry.Has(providerName))
        {
            backendRegistry.Add(new BackendDefinition
            {
                Name = providerName,
                Endpoint = ps.Endpoint,
                DefaultModel = ps.Model,
                IsLocal = providerName is "local" or "strata",
            });
        }
        if (!backendRegistry.HasKey(providerName) && !string.IsNullOrWhiteSpace(ps.ApiKey))
            backendRegistry.SetKey(providerName, ps.ApiKey!);
    }
    var clientPool = new LlmClientPool();
    // Seed the routing client with the process-wide key so the default backend (when no
    // per-backend key has been supplied at runtime) keeps working exactly as before.
    var routingLlm = new RoutingLlmClient(session, backendRegistry, clientPool, llm);
    // The process-wide fallback client we currently own (the original `llm`, or
    // the most recently rebuilt one). Each settings reload that rebuilds the
    // client must dispose exactly this one — disposing only when it still
    // matches `llm` leaked every rebuild after the first.
    ILlmClient ownedFallback = llm;
    ansiTui?.SetBackendsProvider(() => backendRegistry.All);

    // ── Settings hot-reload ────────────────────────────────────────────────────────
    // openmono config set llm.* (or a manual edit of settings.json) is picked up in a
    // running session: the file is watched, and on change the default backend is re-synced
    // from llm.*, the process-wide client is rebuilt when endpoint/api_key changed, and
    // the session's active model follows llm.model. See ReloadSettingsLlmAsync.
    using var settingsReloader = new SettingsReloader(
        ConfigPaths.Settings(config.DataDirectory),
        () => ReloadSettingsLlmAsync(routingLlm),
        msg => renderer.WriteWarning(msg));
    // The default backend lives in backends.json / backend-secrets.json: a change there
    // (openmono config set llm.*, config backends ..., the extension) reloads the same way.
    using var backendsReloader = new SettingsReloader(
        backendsFile, () => ReloadSettingsLlmAsync(routingLlm, quietWhenUnchanged: true), _ => { });
    // Safe points (turn start): mtime + size checks, which also work through the read-only
    // configuration directory mount where host-side change notifications may not arrive.
    config.BackendsReload = () =>
    {
        var registryChanged = backendRegistry.ReloadIfChanged(backendsFile);
        var settingsChanged = settingsReloader.Poll();
        var backendsChanged = backendsReloader.Poll();
        if (registryChanged && !settingsChanged && !backendsChanged) backendsReloader.Trigger();
    };
    using var secretsReloader = new SettingsReloader(
        BackendSecretsFile.PathFor(backendsFile), () => ReloadSettingsLlmAsync(routingLlm, quietWhenUnchanged: true), _ => { });

    async Task ReloadSettingsLlmAsync(RoutingLlmClient routing, bool quietWhenUnchanged = false)
    {
        // Re-load the same precedence chain the process started with. On a parse error
        // the loader falls back to the previous in-memory values, so a torn write is
        // tolerated; the next clean write triggers again.
        var newConfig = ConfigLoader.Load(workdir, configPath, trustMode: trustMode);
        newConfig.ResolveVision();

        var endpointChanged = newConfig.Llm.Endpoint != config.Llm.Endpoint;
        var apiKeyChanged = newConfig.Llm.ApiKey != config.Llm.ApiKey;
        var modelChanged = !string.IsNullOrEmpty(newConfig.Llm.Model) && newConfig.Llm.Model != config.Llm.Model;
        var contextChanged = newConfig.Llm.ContextSize != config.Llm.ContextSize;

        // Sampling params (temperature/top_p/top_k/context) are read live from
        // config.Llm on every turn, so mutating the live object is enough for them.
        config.Llm.MergeFrom(newConfig.Llm);

        // The watched files are usually rewritten together (and settings.json carries a
        // mirror of the default backend): only the first reload sees a difference.
        if (quietWhenUnchanged && !endpointChanged && !apiKeyChanged && !modelChanged && !contextChanged)
        {
            backendRegistry.RefreshFromDisk();
            return;
        }

        // Re-sync the "default" backend in the registry so GET /backends, /models and
        // the ACP default-backend path (which resolves through the pool) see the new
        // endpoint/model/key.
        backendRegistry.RefreshFromDisk();
        var def = defaultIsTransient ? backendRegistry.Get(BackendRegistry.DefaultBackendName) : null;
        if (def is not null && !def.Name.Equals(BackendRegistry.DefaultBackendName, StringComparison.Ordinal))
            def = null; // a real default backend now exists; the registry already reloaded it
        if (def is not null)
        {
            backendRegistry.Add(def with
            {
                Endpoint = newConfig.Llm.Endpoint,
                DefaultModel = string.IsNullOrEmpty(newConfig.Llm.Model) ? def.DefaultModel : newConfig.Llm.Model,
            });
            if (!string.IsNullOrWhiteSpace(newConfig.Llm.ApiKey))
                backendRegistry.SetKey(BackendRegistry.DefaultBackendName, newConfig.Llm.ApiKey!);
        }

        // Re-seed the model catalog so /model and inline suggestions offer the
        // (possibly new) endpoint's models. Only seed when a model is configured, so a
        // model-less endpoint change does not wipe the catalog before the refresh lands.
        if (!string.IsNullOrEmpty(newConfig.Llm.Model))
            ModelCatalog.Set([newConfig.Llm.Model]);
        _ = ModelCatalog.RefreshAsync(newConfig.Llm.Endpoint, newConfig.Llm.ApiKey);

        // A live model switch takes effect on the next LLM call via the routing
        // client's session-model injection (default-backend path).
        if (!string.IsNullOrEmpty(newConfig.Llm.Model))
            session.Model = newConfig.Llm.Model;

        // Endpoint or key changed: the baked-in default-backend client must be rebuilt.
        // The TUI default path uses the process-wide fallback (swap it atomically so we
        // keep OnModelReported + active-provider selection); the ACP default path routes
        // through the pool, so invalidate its entry to force a rebuild next turn.
        if (endpointChanged || apiKeyChanged)
        {
            var rebuilt = providerRegistry.CreateClient(newConfig);
            if (rebuilt is OpenAiCompatClient oai)
            {
                oai.OnDebug = debugCallback;
                oai.OnModelReported = m => config.Llm.Model = m;
            }
            if (rebuilt is AnthropicClient ant) ant.OnDebug = debugCallback;
            var oldFallback = routing.Fallback;
            routing.SetFallback(rebuilt);
            if (ReferenceEquals(oldFallback, ownedFallback))
                ownedFallback.Dispose(); // free the HttpClient of the fallback we just replaced
            ownedFallback = rebuilt;
            clientPool.Invalidate(BackendRegistry.DefaultBackendName);
            clientPool.Invalidate(backendRegistry.DefaultName);
            renderer.WriteInfo($"Applied settings change: {config.Llm.Endpoint} (takes effect on your next message).");
        }
        else
        {
            renderer.WriteInfo($"Applied settings change: model={config.Llm.Model ?? "(unchanged)"} (takes effect on your next message).");
        }
    }

    var fileHistory = new FileHistory(config);
    session.Meta.FileHistory = fileHistory;

    using var lspManager = new LspServerManager(config.WorkingDirectory, msg => renderer.WriteInfo(msg));

    var tokenTracker = new TokenTracker();
    session.Meta.TokenTracker = tokenTracker;

    if (ansiTui is not null)
    {
        tokenTracker.OnUsageUpdated = (_, _) => ansiTui.OnTokensUpdated();
    }
    var tools = new ToolRegistry();
    tools.Register(new FileReadTool());
    tools.Register(new ReadOutputTool());
    tools.Register(new FileWriteTool());
    tools.Register(new FileEditTool());
    tools.Register(new GlobTool());
    tools.Register(new GrepTool());
    tools.Register(new BashTool());
    tools.Register(new AgentTool());
    tools.Register(new TodoTool());
    tools.Register(new AskUserTool());
    tools.Register(new HostExecTool());
    tools.Register(new MemorySaveTool(memoryStore));
    tools.Register(new WebFetchTool());
    tools.Register(new WebSearchTool());
    tools.Register(new ListDirectoryTool());
    tools.Register(new ApplyPatchTool());
    tools.Register(new EnterPlanModeTool());
    tools.Register(new CreatePlanTool());
    tools.Register(new ImplementPlanTool());
    tools.Register(new LspTool(lspManager));

    var refDir = ResolveRefDirectory(config);
    tools.Register(new RoslynTool(referenceDirectory: refDir));

    if (config.AutoDetectCodeGraph)
    {
        await AutoDetectCodeGraphAsync(config, renderer);
    }

    var graphifyJson = Path.Combine(config.WorkingDirectory, "graphify-out", "graph.json");
    if (File.Exists(graphifyJson))
        renderer.WriteInfo("graphify graph detected — use: graphify query/path/explain via Bash.");
    else if (File.Exists(Path.Combine(config.WorkingDirectory, "graphify-out", "GRAPH_REPORT.md")))
        renderer.WriteInfo("graphify-out/ found but graph.json missing. Run: openmono graphify");

    var playbookLoader = new PlaybookLoader(config.Playbooks.Paths);
    var playbookRegistry = new PlaybookRegistry();
    playbookRegistry.RegisterAll(playbookLoader.LoadAll());
    var playbookExecutor = new PlaybookExecutor(llm, tools, renderer, config, permissions);
    tools.Register(new PlaybookTool(playbookRegistry, playbookExecutor));

    var systemPrompt = await SystemPrompt.BuildAsync(config, memoryStore, playbookRegistry);

    // Host mode: when the launcher injected the host-daemon env (openmono
    // agent --host), pair now so HOST:ON is live from the first turn; the
    // standing orders reach the model through the session-state notice. No env → stays sandboxed, HOST_EXEC falls through as a
    // normal question and /host on can pair manually.
    var hostGateway = await HostGatewayBootstrap.GetOrCreateAsync(session);
    if (hostGateway is not null)
    {
        session.Meta.HostEnabled = true;
        renderer.WriteInfo($"HOST:ON — paired to {hostGateway.BaseUrl} (run as {hostGateway.RunAs}, sudo={hostGateway.Sudo}). Host actions ask a HOST EXECUTION card first.");
    }

    session.AddMessage(new Message { Role = MessageRole.System, Content = systemPrompt });

    using var mcpManager = new McpServerManager(msg => renderer.WriteInfo(msg));
    var mcpConfigs = config.McpServers.Select(kv => new McpServerConfig
    {
        Name = kv.Key,
        Command = kv.Value.Command,
        Args = kv.Value.Args,
        Env = kv.Value.Env,
        Enabled = kv.Value.Enabled,
        Url = kv.Value.Url,
        Transport = kv.Value.Transport,
        Headers = kv.Value.Headers,
        BearerToken = kv.Value.BearerToken,
        TokenEnv = kv.Value.TokenEnv,
        OAuth = kv.Value.OAuth == true,
        TimeoutSeconds = kv.Value.Timeout ?? 30,
    });
    await mcpManager.InitializeAsync(mcpConfigs, tools, CancellationToken.None);

    var acp = config.AcpServer ?? new AcpServerSettings();
    AcpHostedService? acpHost = null;
    CancellationTokenSource? acpCts = null;
    Exception? acpStartError = null;

    if (acpOnly && noAcp)
    {
        renderer.WriteError("--acp-only and --no-acp are mutually exclusive.");
        return;
    }

    // Headless runs never start the ACP server: one turn, then exit.
    if (headless) noAcp = true;





    if (acpOnly) acp.Enabled = true;
    if (EnvFlag_Truthy(Environment.GetEnvironmentVariable("OPENMONO_ACP_ENABLED")))
        acp.Enabled = true;

    if (acp.Enabled && !noAcp)
    {
        if (acpPort.HasValue) acp.Port = acpPort.Value;
        if (Environment.GetEnvironmentVariable("ACP_PORT") is { Length: > 0 } envPort
            && int.TryParse(envPort, out var envPortInt))
            acp.Port = envPortInt;




        var hostWorkspaceExternal = Environment.GetEnvironmentVariable("HOST_WORKSPACE_PATH");




        var runningInDocker = File.Exists("/.dockerenv");
        // ACP always binds loopback. BindAllInterfaces is ignored (see AcpServer).

        Environment.SetEnvironmentVariable("HOST_WORKSPACE_PATH",
            hostWorkspaceExternal ?? config.WorkingDirectory);
        Environment.SetEnvironmentVariable("HOST_ACP_PORT",
            Environment.GetEnvironmentVariable("HOST_ACP_PORT") ?? acp.Port.ToString());







        var lockWorkspaceMount = runningInDocker ? "/workspace" : config.WorkingDirectory;

        var acpServices = new ServiceCollection();
        acpServices.AddSingleton(config);
        acpServices.AddSingleton<ILlmClient>(llm);
        acpServices.AddSingleton(tools);
        acpServices.AddSingleton<IOutputSink>(renderer);
        acpServices.AddSingleton<IInputReader>(renderer);
        acpServices.AddSingleton<ILiveFeedback>(renderer);

        acpServices.AddSingleton(backendRegistry);
        acpServices.AddSingleton(new AcpSessionStore(config, acp, backends: backendRegistry));
        var lockFileWriter = new AcpLockFileWriter(acp, lockWorkspaceMount);
        acpServices.AddSingleton(lockFileWriter);
        acpServices.AddSingleton(playbookRegistry);
        acpServices.AddSingleton(memoryStore);
        acpServices.AddSingleton(clientPool);
        acpServices.AddSingleton(sp => new ConversationLoopFactory(
            sp.GetRequiredService<ToolRegistry>(),
            sp.GetRequiredService<AppConfig>(),
            sp.GetRequiredService<IOutputSink>(),
            sp.GetRequiredService<IInputReader>(),
            sp.GetRequiredService<ILiveFeedback>(),
            sp.GetRequiredService<PlaybookRegistry>(),
            sp.GetRequiredService<MemoryStore>()));
        acpServices.AddSingleton(sp => new AcpTurnRunnerFactory(
            sp.GetRequiredService<ConversationLoopFactory>(),
            sp.GetRequiredService<AcpServerSettings>(),
            sp.GetRequiredService<PlaybookRegistry>(),
            sp.GetRequiredService<MemoryStore>(),
            sp.GetRequiredService<BackendRegistry>(),
            sp.GetRequiredService<LlmClientPool>()));

        acpCts = new CancellationTokenSource();
        acpHost = new AcpHostedService(acp, acpServices, lockFileWriter);
        try
        {
            await acpHost.StartAsync(acpCts.Token);
            renderer.WriteInfo($"ACP server listening on http://127.0.0.1:{acp.Port}");
            renderer.WriteInfo($"ACP auth token file: {System.IO.Path.Combine(AcpAuthToken.ResolveDirectory(acp.Port, acp.TokenDirectory), AcpAuthToken.FileName)} " +
                               "(0600, new each start). Send it as Authorization: Bearer.");
            renderer.WriteInfo($"Lock file: {lockFileWriter.LockFilePath}");
        }
        catch (Exception ex)
        {




            acpStartError = ex;
            renderer.WriteWarning($"ACP server failed to start: {ex.Message}");
            if (!acpOnly)
                renderer.WriteWarning("Continuing without ACP. Pass --no-acp to silence this on subsequent runs.");
            await acpHost.DisposeAsync();
            acpHost = null;
            acpCts.Dispose();
            acpCts = null;
        }
    }

    if (acpOnly)
    {
        if (acpHost is null)
        {
            renderer.WriteError(AcpStartupError.Message(acp.Port, acpStartError));
            return;
        }

        renderer.WriteInfo("Running in --acp-only mode. Send SIGINT (Ctrl+C) or SIGTERM to stop.");

        var shutdown = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdown.TrySetResult();
        };

        static System.Runtime.InteropServices.PosixSignalRegistration? TryRegisterPosixSignal(
            System.Runtime.InteropServices.PosixSignal signal,
            TaskCompletionSource shutdownSignal)
        {
            try
            {
                return System.Runtime.InteropServices.PosixSignalRegistration.Create(signal, ctx =>
                {
                    ctx.Cancel = true;
                    shutdownSignal.TrySetResult();
                });
            }
            catch (PlatformNotSupportedException)
            {
                return null;
            }
        }

        using var sigTerm = TryRegisterPosixSignal(System.Runtime.InteropServices.PosixSignal.SIGTERM, shutdown);
        using var sigQuit = TryRegisterPosixSignal(System.Runtime.InteropServices.PosixSignal.SIGQUIT, shutdown);

        await shutdown.Task;
        renderer.WriteInfo("Stopping ACP server…");
        try
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await acpHost.StopAsync(stopCts.Token);
            await acpHost.DisposeAsync();
        }
        catch (Exception ex)
        {
            renderer.WriteWarning($"ACP shutdown: {ex.Message}");
        }
        return;
    }

    var checkpointer = new Checkpointer(routingLlm, () => session.ContextSizeOr(config.Llm.ContextSize)) { Config = config };

    var commands = new CommandRegistry();
    commands.Register(new HelpCommand());
    commands.Register(new StatusCommand());
    commands.Register(new StatsCommand());
    commands.Register(new InitCommand());
    commands.Register(new UndoCommand());
    commands.Register(new DebugCommand());
    commands.Register(new ResumeCommand());
    commands.Register(new ExportCommand());
    commands.Register(new ClearCommand());
    commands.Register(new CheckpointCommand(checkpointer));
    commands.Register(new ArchiveCommand());
    commands.Register(new ThinkCommand());
    commands.Register(new SettingsCommand());
    commands.Register(new SettingsCommand("config"));
    commands.Register(new ModeCommand());
    commands.Register(new HostCommand());
    commands.Register(new PromptCommand());
    commands.Register(new ModelCommand());
    commands.Register(new GitCommand());
    commands.Register(new ModelsCommand());
    commands.Register(new BtwCommand());

    // Reminder scheduler: background service that injects due prompts into the
    // session. Fires via the TUI queue (idle → wakes the blocked input reader;
    // mid-turn → picked up at the next tool seam by the dequeue provider).
    var promptStore = new ScheduledPromptStore(config.DataDirectory);
    SchedulerService? scheduler = null;
    CancellationTokenSource? currentTurnCts = null;
    var compactor = new Compactor(routingLlm, () => session.ContextSizeOr(config.Llm.ContextSize)) { Config = config };
    OpenMono.Session.ContentCache.PruneInBackground(config.DataDirectory);
    var loop = new ConversationLoop(routingLlm, tools, permissions, renderer, renderer, renderer, config, session, compactor, memoryStore,
        checkpointer: checkpointer,
        dequeuePendingUserInput: () => ansiTui?.DequeueMessage(),
        onPendingUserInputInjected: text => ansiTui?.AddUserMessage(text),
        schedulerFactory: () => scheduler,
        reasoningProfile: () => session.Settings?.ReasoningProfile ?? OpenMono.Llm.ReasoningResolver.Profile(config, config.Llm.Endpoint, session.Model ?? config.Llm.Model));

    scheduler = new SchedulerService(promptStore, async prompt =>
    {
        var message = prompt.BuildFiredMessage();
        if (ansiTui is not null)
        {
            ansiTui.EnqueueScheduledMessage(message);
        }
        else
        {
            // Non-TUI surface: run the turn directly.
            using var firedCts = new CancellationTokenSource();
            currentTurnCts = firedCts;
            try { await loop.RunTurnAsync(message, null, firedCts.Token); }
            finally { currentTurnCts = null; }
        }
    });
    commands.Register(new RemindCommand(scheduler));
    tools.Register(new SchedulePromptTool());

    commands.Register(new RetryCommand(loop));
    commands.Register(new CompactCommand(loop));
    commands.Register(new PlanCommand(loop));
    commands.Register(new PlaybookCommand(loop, playbookRegistry));
    commands.Register(new PlansCommand());

    renderer.EnableCommandSuggestions(commands);

    bool TryDispatchDuringTurn(string text)
    {
        var parts = text.Split(' ', 2);
        var cmdName = parts[0];
        if (!cmdName.StartsWith('/')) return false;

        var cmd = commands.Resolve(cmdName);
        if (cmd is null || !cmd.SafeDuringActiveTurn) return false;

        var cmdArgs = parts.Length > 1 ? parts[1..] : Array.Empty<string>();
        ansiTui?.AddUserMessage(text);

        _ = Task.Run(async () =>
        {
            try
            {
                var ctx = new CommandContext
                {
                    Session = session,
                    ToolRegistry = tools,
                    CommandRegistry = commands,
                    Config = config,
                    Renderer = renderer,
                    WorkingDirectory = config.WorkingDirectory,
                    Llm = llm,
                    BackendRegistry = backendRegistry,
                    LlmClientPool = clientPool,
                    Scheduler = scheduler,
                };
                await cmd.ExecuteAsync(cmdArgs, ctx, CancellationToken.None);
            }
            catch (Exception ex)
            {
                renderer.WriteError($"/{cmd.Name} failed: {ex.Message}");
            }
        });

        return true;
    }

    ansiTui?.SetCommandDuringTurnHandler(TryDispatchDuringTurn);

    await hookRunner.RunSessionStartHooksAsync(CancellationToken.None);

    ansiTui?.EnterFullScreen();

    renderer.WriteWelcome(config.Llm.Model, config.Llm.Endpoint);

    scheduler.Start();

    // ── Headless one-shot (-p/--prompt) ─────────────────────────────────────
    // Run a single turn and exit: reply streams to stdout, everything else to
    // stderr. Exit codes: 0 ok · 1 turn error · 130 cancelled (Ctrl+C).
    if (headless)
    {
        var promptText = headlessPrompt!.Trim();
        if (promptText == "-")
            promptText = (await Console.In.ReadToEndAsync()).Trim();
        if (promptText.Length == 0)
        {
            renderer.WriteError("headless: empty prompt (pass text after -p, or pipe it with -p -)");
            Environment.ExitCode = 1;
            scheduler.Dispose();
            loop.Dispose();
            return;
        }

        promptText = FileReferenceResolver.TransformRelativeReferences(promptText, config.WorkingDirectory);

        // --yes: auto-approve write/MCP tools for this run only (never persisted).
        if (headlessAutoApprove) session.Meta.AutoApproveWrites = true;

        using var headlessCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; headlessCts.Cancel(); };
        currentTurnCts = headlessCts;

        var headlessExit = 0;
        try
        {
            await loop.RunTurnAsync(promptText, null, headlessCts.Token);
        }
        catch (OperationCanceledException)
        {
            renderer.WriteWarning("Headless run cancelled.");
            headlessExit = 130;
        }
        catch (Exception ex)
        {
            renderer.WriteError($"Headless turn failed: {ex.Message}");
            Log.Error("Headless turn failed", ex);
            headlessExit = 1;
        }
        finally
        {
            currentTurnCts = null;
            Console.Out.Flush();
        }

        try
        {
            await sessionManager.SaveAsync(session, CancellationToken.None);
            renderer.WriteInfo($"Session saved: {session.Id}");
        }
        catch (Exception ex)
        {
            Log.Warn($"Headless session save failed: {ex.Message}");
        }

        scheduler.Dispose();
        loop.Dispose();
        Environment.ExitCode = headlessExit;
        return;
    }

    Task? warmupTask = null;
    if (!await IsServerWarmAsync(config.Llm.Endpoint, config.Llm.ApiKey))
    {
        renderer.WriteInfo("Warming KV cache in background — first response will be slower.");
        warmupTask = SendWarmupAsync(config.Llm.Endpoint, systemPrompt, tools.BuildToolDefinitions(), config.Llm.Model, config.Llm.ApiKey);
    }

    var lastCtrlCExitTime = DateTime.MinValue;

    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        var now = DateTime.UtcNow;

        if (currentTurnCts is { IsCancellationRequested: false })
        {
            currentTurnCts.Cancel();
            lastCtrlCExitTime = now;

            if (ansiTui is null)
                Console.Error.WriteLine("\x1b[43;30m  ^C  Press Ctrl+C one more time to exit  \x1b[0m");
            return;
        }

        if ((now - lastCtrlCExitTime).TotalSeconds <= 1.5)
        {




            try { acpHost?.StopAsync(CancellationToken.None).GetAwaiter().GetResult(); }
            catch (Exception ex) { Log.Debug($"ACP host stop on exit failed: {ex.Message}"); }
            ProcessWatchdog.ScheduleHardKill();
            ansiTui?.SafeExit();
            Environment.Exit(0);
        }
        lastCtrlCExitTime = now;
    };

    while (true)
    {
        string input;
        try
        {
            if (ansiTui is not null && session.Meta.PlanMode && session.Meta.LastPlanContent is { Length: > 0 })
            {
                var key = ansiTui.ReadMenuKey('1', '2', '3');
                input = key == '\0'
                    ? InputSanitizer.SanitizeUserInput(renderer.ReadInput())
                    : key.ToString();
            }
            else
            {
                input = InputSanitizer.SanitizeUserInput(renderer.ReadInput());
            }
        }
        catch (OperationCanceledException)
        {

            break;
        }

        if (string.IsNullOrWhiteSpace(input))
            continue;

        if (input.Trim() is "exit" or "quit" or "q")
        {
            if (currentTurnCts is { } activeCts && !activeCts.IsCancellationRequested)
                activeCts.Cancel();
            else
                renderer.WriteInfo("Nothing is running. Type /quit to exit OpenMono.");
            continue;
        }

        if (input.StartsWith('/'))
        {

            if (input.Trim() == "/")
            {
                try
                {
                    var picked = renderer.ShowCommandPicker(commands);
                    if (picked is null) continue;
                    input = picked;
                }
                catch
                {
                    input = "/help";
                }
            }

            var parts = input.Split(' ', 2);
            var cmdName = parts[0];
            var cmdArgs = parts.Length > 1 ? parts[1..] : Array.Empty<string>();

            if (cmdName is "/quit" or "/exit" or "/q")
            {
                ProcessWatchdog.ScheduleHardKill();
                ansiTui?.SafeExit();
                Environment.Exit(0);
            }

            var cmd = commands.Resolve(cmdName);
            if (cmd is not null)
            {
                using var cmdCts = new CancellationTokenSource();
                currentTurnCts = cmdCts;
                var ctx = new CommandContext
                {
                    Session = session,
                    ToolRegistry = tools,
                    CommandRegistry = commands,
                    Config = config,
                    Renderer = renderer,
                    WorkingDirectory = config.WorkingDirectory,
                    Llm = llm,
                    BackendRegistry = backendRegistry,
                    LlmClientPool = clientPool,
                    Scheduler = scheduler,
                };
                try
                {
                    await cmd.ExecuteAsync(cmdArgs, ctx, cmdCts.Token);
                }
                catch (OperationCanceledException)
                {
                    renderer.WriteWarning("Command cancelled.");
                    Log.Info("Command cancelled by user.");
                }
                finally
                {
                    currentTurnCts = null;
                }
                continue;
            }

            renderer.WriteWarning($"Unknown command: {cmdName}. Type / to see available commands.");
            continue;
        }

        // Transform relative @ file references to absolute paths
        // The agent will call FileRead to load files (per system prompt)
        var transformedInput = FileReferenceResolver.TransformRelativeReferences(input, config.WorkingDirectory);

        // TUI plan-decision menu: when a plan is awaiting a decision (CreatePlan presented one
        // and we're still in Plan mode), map 1/2/3 to the same routing the extension buttons use.
        if (session.Meta.PlanMode && session.Meta.LastPlanContent is { Length: > 0 })
        {
            var choice = input.Trim().ToLowerInvariant() switch
            {
                "1" or "auto" or "implement" => "auto",
                "2" or "ask" or "gated" => "gated",
                "3" or "keep" => "keep",
                _ => null,
            };
            if (choice == "keep")
            {
                renderer.WriteInfo("What would you like to change or add to the plan? (press Enter to keep planning without changes)");
                var refinement = InputSanitizer.SanitizeUserInput(renderer.ReadInput()).Trim();
                if (refinement.Length == 0)
                {
                    renderer.WriteInfo("Staying in Plan mode — press 3 to refine, or 1 (auto) / 2 (ask before edits) to implement.");
                    continue;
                }
                input = refinement;
                renderer.WriteInfo("♻ Refining the plan…");
                transformedInput = ModeInstructions.RefinePlan(
                    FileReferenceResolver.TransformRelativeReferences(refinement, config.WorkingDirectory));
            }
            if (choice is "auto" or "gated")
            {
                // One-time gate before any work begins: implementation never starts silently.
                renderer.WriteInfo("Start implementing this plan? (y/n)");
                var confirm = ansiTui is not null
                    ? ansiTui.ReadMenuKey('y', 'n')
                    : (InputSanitizer.SanitizeUserInput(renderer.ReadInput()).Trim().ToLowerInvariant() is "y" or "yes" ? 'y' : 'n');
                if (confirm != 'y')
                {
                    renderer.WriteInfo("Held off — still in Plan mode. Press 1 (auto) / 2 (ask before edits), or 3 to refine.");
                    continue;
                }

                var (_, autoApprove, instruction) = ModeInstructions.ResolvePlanDecision(choice);
                session.Meta.PlanMode = false;
                session.Meta.AutoApproveWrites = autoApprove;
                session.Meta.LastPlanContent = null;
                renderer.WriteInfo($"Switched to Build mode — implementing{(autoApprove ? "" : " (you'll be prompted before edits)")}.");
                transformedInput = instruction;
            }
            // else: unrecognized input → treat as a plan refinement (fall through normally).
        }

        ansiTui?.AddUserMessage(input);
        using var turnCts = new CancellationTokenSource();
        currentTurnCts = turnCts;
        if (ansiTui is not null) ansiTui.CurrentTurnCts = turnCts;
        if (warmupTask is not null)
        {
            renderer.WriteInfo(warmupTask.IsCompleted
                ? "KV cache warm — responses will be fast."
                : "KV cache still warming — this response will be slower.");
            warmupTask = null;
        }

        // Drain any images stashed by a binary-clipboard paste (Ctrl+V with an
        // image in the clipboard). Drained per turn so a pasted image is sent
        // with the next message.
        IReadOnlyList<ImagePart>? imageParts = ansiTui?.PendingImageParts;

        try
        {
            await loop.RunTurnAsync(transformedInput, imageParts, turnCts.Token);
        }
        catch (OperationCanceledException)
        {
            renderer.WriteWarning("Request cancelled.");
            Log.Info("Request cancelled by user.");
        }
        catch (HttpRequestException ex)
        {
            if (ex.StatusCode is null)
            {
                renderer.WriteError($"LLM error: {ex.Message}");
                await TryRecoverLlamaServerAsync(renderer, config.WorkingDirectory, config.Llm.Endpoint, config.Llm.ApiKey);
            }
            else
            {
                renderer.WriteError($"LLM error: {ex.Message}");
                var hint = ex.StatusCode switch
                {
                    System.Net.HttpStatusCode.InternalServerError =>
                        "llama-server returned 500. Likely causes: context too long (KV cache overflow), " +
                        "out of GPU memory, or model crash.\n" +
                        "Check logs: docker logs llama-server --tail 40",
                    System.Net.HttpStatusCode.ServiceUnavailable =>
                        "llama-server is busy or still loading — wait a moment and try again.\n" +
                        "Check status: curl http://localhost:7474/health",
                    System.Net.HttpStatusCode.TooManyRequests =>
                        "llama-server rate limit hit — wait a moment and try again.",
                    System.Net.HttpStatusCode.BadRequest =>
                        "llama-server rejected the request (400). The conversation may be malformed.\n" +
                        "Try starting a new session: /new",
                    _ =>
                        "Check: curl http://localhost:7474/health",
                };
                renderer.WriteInfo(hint);
            }
            Log.Error("LLM connection failed", ex);
        }
        catch (Exception ex)
        {
            renderer.WriteError($"Unexpected error: {ex.Message}");
            if (Log.LogPath is not null)
                renderer.WriteInfo($"Details logged to: {Log.LogPath}");
            Log.Error("Unhandled exception in conversation turn", ex);
        }
        finally
        {
            currentTurnCts = null;
            if (ansiTui is not null) ansiTui.CurrentTurnCts = null;
            // Scope plan auto-approve to the single implementation turn — never let it persist
            // across the session (that would silently disable all future permission prompts).
            session.Meta.AutoApproveWrites = false;
        }

        try
        {
            await sessionManager.SaveAsync(session, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Warn($"Session autosave failed (turn loop): {ex.Message}");
        }
    }

    ansiTui?.ExitFullScreen();
    scheduler.Dispose();

    await sessionManager.SaveAsync(session, CancellationToken.None);
    renderer.WriteInfo($"Session saved: {session.Id}");
}

static async Task<bool> IsServerWarmAsync(string endpoint, string? apiKey)
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        if (!string.IsNullOrWhiteSpace(apiKey))
            http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
        var metrics = await http.GetStringAsync($"{LoopbackAlias.Apply(endpoint)}/metrics");
        var line = metrics.Split('\n')
            .FirstOrDefault(l => l.StartsWith("llamacpp:prompt_tokens_total"));
        if (line is not null && double.TryParse(line.Split(' ').LastOrDefault(), out var tokens) && tokens > 0)
        {
            Log.Debug($"[warmup] Server already processed {tokens} prompt tokens — skipping.");
            return true;
        }
    }
    catch (Exception ex) { Log.Debug($"Server warmth probe failed: {ex.Message}"); }
    return false;
}

static async Task SendWarmupAsync(string endpoint, string systemPrompt, System.Text.Json.JsonElement toolDefs, string model, string? configuredApiKey = null)
{
    var baseUrl = LoopbackAlias.Apply(endpoint);
    var apiKey = (string.IsNullOrEmpty(configuredApiKey) ? null : configuredApiKey)
               ?? Environment.GetEnvironmentVariable("OPENMONO_API_KEY")
               ?? Environment.GetEnvironmentVariable("LLAMA_API_KEY")
               ?? "";

    var bodyDict = new Dictionary<string, object?>
    {
        ["model"] = model,
        ["messages"] = new object[]
        {
            new { role = "system", content = systemPrompt },
            new { role = "user",   content = "ping" },
        },
        ["max_tokens"] = 1,
        ["temperature"] = 0.0,
        ["stream"] = false,
        ["tool_choice"] = "none",
    };

    if (toolDefs.ValueKind == System.Text.Json.JsonValueKind.Array && toolDefs.GetArrayLength() > 0)
        bodyDict["tools"] = toolDefs;

    var json = System.Text.Json.JsonSerializer.Serialize(bodyDict);
    using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/chat/completions")
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
    };
    if (!string.IsNullOrEmpty(apiKey))
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");

    var t0 = DateTime.UtcNow;
    try
    {
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var elapsed = (DateTime.UtcNow - t0).TotalSeconds;
        Log.Debug($"[warmup] Done in {elapsed:F1}s — full prompt + tools cached.");
    }
    catch (Exception ex)
    {
        Log.Debug($"[warmup] Failed (non-fatal): {ex.Message}");
    }
}

static async Task TryRecoverLlamaServerAsync(IRenderer renderer, string workingDirectory, string endpoint, string? apiKey)
{
    renderer.WriteWarning($"llama-server isn't reachable at {endpoint}");

    var healthUrl = $"{endpoint.TrimEnd('/')}/health";
    var composeFile = Path.Combine(workingDirectory, "docker", "docker-compose.yml");
    var composeDir = Path.GetDirectoryName(composeFile)!;

    var dockerBin = OperatingSystem.IsWindows() ? "docker.exe" : "docker";
    var dockerAvailable = (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator)
        .Any(dir => File.Exists(Path.Combine(dir, dockerBin)));

    if (!dockerAvailable)
    {
        renderer.WriteWarning("docker is not accessible from inside this container.");
        renderer.WriteInfo("On your host machine run:");
        renderer.WriteInfo("  cd ~/openmono.ai/docker");
        renderer.WriteInfo("  docker compose up -d llama-server");
        var hostHealthUrl = healthUrl.Replace("llama-server", "localhost");
        renderer.WriteInfo($"Check: curl {hostHealthUrl}  (HTTP 200 = ready)");
        renderer.WriteInfo($"Watching {healthUrl} — I'll notify you when it's up (Ctrl+C to skip)...");
        await PollHealthAsync(renderer, healthUrl, apiKey, timeoutSeconds: 300);
        return;
    }

    var answer = await renderer.AskUserAsync("Start llama-server now? [y/N]", CancellationToken.None);
    if (!answer.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) &&
        !answer.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase))
        return;

    renderer.WriteInfo("Starting llama-server...");
    try
    {
        var startDir = File.Exists(composeFile) ? composeDir : workingDirectory;
        var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "docker",
            Arguments = "compose --profile full up -d llama-server",
            UseShellExecute = false,
            WorkingDirectory = startDir,
        });
        if (proc is null)
        {
            renderer.WriteWarning("Could not launch docker — is Docker installed and on PATH?");
            return;
        }
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0)
        {
            renderer.WriteWarning("docker compose failed — run it manually to see the error output.");
            return;
        }

        renderer.WriteInfo($"Container started. Polling {healthUrl}...");
        await PollHealthAsync(renderer, healthUrl, apiKey, timeoutSeconds: 120);
    }
    catch (Exception startEx)
    {
        renderer.WriteWarning($"Could not start llama-server: {startEx.Message}");
    }
}

static async Task PollHealthAsync(IRenderer renderer, string healthUrl, string? apiKey, int timeoutSeconds)
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    if (!string.IsNullOrWhiteSpace(apiKey))
        http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
    var started = DateTime.UtcNow;
    var deadline = started.AddSeconds(timeoutSeconds);
    var lastStatus = "";

    while (DateTime.UtcNow < deadline)
    {
        var elapsed = (int)(DateTime.UtcNow - started).TotalSeconds;
        string status;
        bool ready, isHttpResponse;
        try
        {
            var resp = await http.GetAsync(LoopbackAlias.Apply(healthUrl));
            var body = (await resp.Content.ReadAsStringAsync()).Trim();
            var snippet = body.Length > 120 ? body[..120] + "…" : body;
            status = $"HTTP {(int)resp.StatusCode} — {snippet}";
            ready = resp.IsSuccessStatusCode;
            isHttpResponse = true;
        }
        catch (Exception pollEx)
        {
            status = pollEx.InnerException?.Message ?? pollEx.Message;
            ready = false;
            isHttpResponse = false;
        }

        if (status != lastStatus)
        {
            if (isHttpResponse)
                renderer.WriteInfo($"  [{elapsed,3}s] → {status}");
            else
                renderer.WriteWarning($"[{elapsed,3}s] → {status}");
            lastStatus = status;
        }

        if (ready)
        {
            renderer.WriteToolSuccess($"Ready after {elapsed}s — retry your message.");
            return;
        }

        await Task.Delay(2000);
    }

    renderer.WriteWarning($"Timed out after {timeoutSeconds}s. Last response: {lastStatus}");
    renderer.WriteInfo("Check logs: docker logs llama-server --tail 20");
}

static async Task TryDetectActualModelAsync(AppConfig config, Action<string>? warn = null)
{
    using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    if (!string.IsNullOrWhiteSpace(config.Llm.ApiKey))
        http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.Llm.ApiKey);
    var baseUrl = config.Llm.Endpoint.TrimEnd('/');

    // Context size is resolved exactly once per startup, before (and independently of) model
    // detection below, so neither its early returns nor a /props failure can skip it — and
    // never from a silent config default.
    try
    {
        var detection = await new OpenMono.Llm.ContextSizeDetector(http, baseUrl).DetectAsync();
        OpenMono.Utils.ContextSizeResolver.ApplyDetection(detection, config.Llm, warn);
    }
    catch (Exception ex)
    {
        Log.Debug($"context-size detection failed ({ex.GetType().Name})");
        OpenMono.Utils.ContextSizeResolver.ApplyDetection(null, config.Llm, warn);
    }

    // Cache key stays canonical (host localhost); only outbound requests are aliased.
    var probeUrl = LoopbackAlias.Apply(config.Llm.Endpoint);

    try
    {
        var url = $"{probeUrl}/props";
        var json = await http.GetStringAsync(url);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;

        string? name = null;
        if (root.TryGetProperty("model_alias", out var alias)
            && alias.ValueKind == System.Text.Json.JsonValueKind.String
            && !string.IsNullOrWhiteSpace(alias.GetString()))
        {
            name = alias.GetString();
        }
        else if (root.TryGetProperty("model_path", out var path)
            && path.ValueKind == System.Text.Json.JsonValueKind.String
            && !string.IsNullOrWhiteSpace(path.GetString()))
        {
            name = DisplayNameFromPath(path.GetString()!);
        }
        else if (root.TryGetProperty("default_generation_settings", out var ds)
            && ds.ValueKind == System.Text.Json.JsonValueKind.Object
            && ds.TryGetProperty("model", out var m)
            && m.ValueKind == System.Text.Json.JsonValueKind.String
            && !string.IsNullOrWhiteSpace(m.GetString()))
        {
            name = DisplayNameFromPath(m.GetString()!);
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            config.Llm.Model = name!;
            Log.Debug($"Detected model from /props: {name}");
        }

        config.Llm.ServerReasoning = OpenMono.Utils.ServerReasoningInfo.FromProps(root);
        // Share the probe result across processes (TUI ↔ ACP server) and with
        // /model switches, keyed by what the server actually loaded.
        config.Capabilities.Set(baseUrl, config.Llm.Model, config.Llm.ServerReasoning);
        Log.Debug($"Detected reasoning from /props: format={config.Llm.ServerReasoning.ReasoningFormat ?? "n/a"} in_content={config.Llm.ServerReasoning.ReasoningInContent} template_thinking={config.Llm.ServerReasoning.HasThinkingTemplate} effort_levels=[{string.Join(",", config.Llm.ServerReasoning.EffortLevels ?? [])}] source={config.Llm.ServerReasoning.EffortSource ?? "none"}");

        // Vision is auto-detected from what the server actually loaded, via the
        // "modalities.vision" capability llama.cpp reports in /props — no
        // install-time guess to go stale. An explicit inference.vision_enabled
        // in settings.json overrides the probe (e.g. to force-disable).
        var reportedVision = OpenMono.Config.AppConfig.ParsePropsVision(root);
        if (reportedVision.HasValue && !config.Inference.VisionEnabled.HasValue)
        {
            if (reportedVision.Value && !config.VisionEnabled)
            {
                config.VisionEnabled = true;
                Log.Info("Vision enabled: the inference server reports image input support.");
            }
            else if (!reportedVision.Value && config.VisionEnabled)
            {
                // The server explicitly says it cannot take images — trust
                // that over any env/default guess.
                config.VisionEnabled = false;
                Log.Debug("Vision disabled: the inference server reports no image input support.");
            }
        }

        if (!string.IsNullOrWhiteSpace(name)) return;
    }
    catch (Exception ex)
    {
        Log.Debug($"/props unavailable ({ex.GetType().Name}); trying /v1/models");
    }

    try
    {
        var json = await http.GetStringAsync($"{probeUrl}/v1/models");
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("data", out var data)
            && data.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idEl)
                    && idEl.ValueKind == System.Text.Json.JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(idEl.GetString()))
                {
                    var name = idEl.GetString()!;
                    config.Llm.Model = name;
                    Log.Debug($"Detected model from /v1/models: {name}");
                    return;
                }
            }
        }
    }
    catch (Exception ex)
    {
        Log.Debug($"/v1/models unavailable ({ex.GetType().Name}); using configured model {config.Llm.Model}");
    }
}

static string DisplayNameFromPath(string modelPath)
{

    var basename = Path.GetFileNameWithoutExtension(modelPath);
    if (string.IsNullOrWhiteSpace(basename)) return modelPath;

    return System.Text.RegularExpressions.Regex.Replace(
        basename,
        @"-(ud-|il-)?(q\d+_[^-]*|f16|f32|bf16|fp16)$",
        "",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
}

static string? ResolveRefDirectory(AppConfig config)
{

    var candidates = new[]
    {
        "/ref",
        Path.Combine(config.WorkingDirectory, "ref"),
        Environment.GetEnvironmentVariable("OPENMONO_REF_DIR"),
    };

    foreach (var path in candidates)
    {
        if (path is not null && Directory.Exists(path)
            && Directory.EnumerateFileSystemEntries(path).Any())
            return Path.GetFullPath(path);
    }

    return null;
}

static async Task AutoDetectCodeGraphAsync(AppConfig config, IRenderer renderer)
{

    if (config.McpServers.ContainsKey("code-graph"))
        return;

    try
    {

        var (exitCode, _, _) = await ProcessRunner.RunAsync(
            "code-review-graph --version", config.WorkingDirectory, timeoutMs: 5000);
        if (exitCode != 0)
            return;

        var graphDbPaths = new[]
        {
            Path.Combine(config.DataDirectory, "graph-db"),
            Path.Combine(config.WorkingDirectory, ".code-review-graph"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".code-review-graph"),
        };

        var hasGraph = graphDbPaths.Any(p => Directory.Exists(p) && Directory.EnumerateFileSystemEntries(p).Any());

        if (!hasGraph)
        {
            renderer.WriteInfo("code-review-graph found but no graph built. Run: code-review-graph build --repo .");
            return;
        }

        config.McpServers.TryAdd("code-graph", new McpServerSettings
        {
            Command = "code-review-graph",
            Args = ["serve"],
            Enabled = true,
        });

        renderer.WriteInfo("code-review-graph detected — registering as MCP server.");
    }
    catch (Exception ex)
    {
        Log.Debug($"code-review-graph autodetect failed: {ex.Message}");
    }
}

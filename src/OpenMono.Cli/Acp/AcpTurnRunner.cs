using System.Text;
using System.Text.Json;
using OpenMono.Cli.Git;
using OpenMono.Config;
using OpenMono.HostBridge;
using OpenMono.Llm;
using OpenMono.Memory;
using OpenMono.Permissions;
using OpenMono.Playbooks;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Acp;

internal record SystemPromptContext(
    AppConfig Config,
    PlaybookRegistry? PlaybookRegistry = null,
    MemoryStore? MemoryStore = null,
    string? CachedPrompt = null);





















public sealed class AcpTurnRunner : IAcpEventSink
{
    private readonly AcpSession _acpSession;
    private readonly SseWriter _writer;
    private readonly ConversationLoopFactory _loopFactory;
    private readonly AcpServerSettings _settings;
    private readonly IAcpUserInteraction _interaction;
    private readonly PlaybookRegistry? _playbookRegistry;
    private readonly MemoryStore? _memoryStore;
    private readonly BackendRegistry _backendRegistry;
    private readonly LlmClientPool _clientPool;
    private string? _cachedSystemPrompt;

    /// <summary>The session's single settings pipeline (attached by the store).</summary>
    private OpenMono.Session.SessionSettings Settings => _acpSession.Settings
        ??= OpenMono.Session.SessionSettings.Attach(
            _acpSession.State, "acp",
            reasoningProfile: () => ModelReasoningProfile.Resolve(
                _acpSession.State.Model, ResolvedServerReasoning(_acpSession.State.Model)));

    public AcpTurnRunner(
        AcpSession session,
        SseWriter writer,
        ConversationLoopFactory loopFactory,
        AcpServerSettings settings,
        BackendRegistry backendRegistry,
        LlmClientPool clientPool,
        PlaybookRegistry? playbookRegistry = null,
        MemoryStore? memoryStore = null)
    {
        _acpSession = session;
        _writer = writer;
        _loopFactory = loopFactory;
        _settings = settings;
        _playbookRegistry = playbookRegistry;
        _memoryStore = memoryStore;
        _backendRegistry = backendRegistry;
        _clientPool = clientPool;
        _interaction = new AcpUserInteractionForwarder(session, writer, settings.PendingUserResponseTimeout);

        // Log system prompt availability on first turn for this session
        if (session.TurnCount == 0)
        {
            Log.Info($"[OMA_INIT] ACP session {session.Id} initialized. PlaybookRegistry available: {(playbookRegistry?.All.Count ?? 0)} playbooks. MemoryStore available: {(memoryStore is not null)}");
        }
    }

    /// <summary>
    /// Resolves the LLM client for the current session. The client is derived from the
    /// session's active backend (falling back to the "default" backend), so a mid-session
    /// backend switch takes effect on the very next turn. The client is cached in the
    /// <see cref="LlmClientPool"/> and invalidated when the backend's key/endpoint changes.
    /// </summary>
    private ILlmClient ResolveLlmClient()
    {
        var backendName = string.IsNullOrWhiteSpace(_acpSession.State.ActiveBackend)
            ? _backendRegistry.DefaultName
            : _acpSession.State.ActiveBackend;

        var backend = _backendRegistry.Get(backendName)
            ?? _backendRegistry.Get(BackendRegistry.DefaultBackendName)
            ?? throw new InvalidOperationException($"Unknown backend '{backendName}' and no 'default' backend configured.");

        var apiKey = _backendRegistry.GetKey(backendName);
        // The default backend's key comes from settings.json (config.Llm.ApiKey) — it is
        // never pushed into the in-memory registry, so fall back to the process-wide key
        // or a named backend (e.g. "local") would hit the endpoint unauthenticated.
        if (apiKey is null && backend.Name.Equals(BackendRegistry.DefaultBackendName, StringComparison.OrdinalIgnoreCase))
            apiKey = _loopFactory.Config.Llm.ApiKey;
        var model = _acpSession.State.Model;

        return _clientPool.GetOrCreate(backend, apiKey, model);
    }



    public async Task RunUserMessageAsync(string userText, CancellationToken ct)
    {
        await using var _ = new EventSinkScope(_acpSession, _writer);
        var trimmed = userText.TrimStart();
        if (trimmed.StartsWith('/') && await TryHandleSlashCommandAsync(trimmed.Trim(), ct))
            return;
        await SubmitUserMessageAsync(userText, null, ct);
    }

    public async Task RunUserMessageAsync(string userText, IReadOnlyList<ContentPart>? imageParts, CancellationToken ct)
    {
        // Safe point: re-read backends.json / backend-secrets.json when the host changed them.
        _backendRegistry.RefreshFromDisk();
        await using var _ = new EventSinkScope(_acpSession, _writer);
        var trimmed = userText.TrimStart();
        if (trimmed.StartsWith('/') && await TryHandleSlashCommandAsync(trimmed.Trim(), ct))
            return;
        await SubmitUserMessageAsync(userText, imageParts, ct);
    }

    /// <summary>
    /// Publishes this turn's SSE writer as the session's broadcast sink for the
    /// turn's duration, so out-of-turn state mutations (REST toggles from the
    /// extension, or another process's edits surfaced by the store's disk
    /// refresh) land on whichever stream is currently connected.
    /// </summary>
    private sealed class EventSinkScope : IAsyncDisposable
    {
        private readonly AcpSession _session;
        public EventSinkScope(AcpSession session, SseWriter writer)
        {
            _session = session;
            session.CurrentEventSink = (evt, payload) => writer.WriteEventAsync(evt, payload);
        }
        public ValueTask DisposeAsync()
        {
            _session.CurrentEventSink = null;
            return ValueTask.CompletedTask;
        }
    }

    private static string SlashHelpText() =>
        "**Commands**\n" +
        "- `/plan [task]` — enter Plan mode (read-only); with a task, propose a plan for it\n" +
        "- `/build` — switch to Build mode (make changes)\n" +
        "- `/mode` — toggle Plan / Build\n" +
        "- `/think` — toggle / set thinking (no arg cycles; `/think [level]` sets a level)\n" +
        "- `/compact [focus]` — summarize history to free context space\n" +
        "- `/playbook <name> [--resume] [--key=value...]` — run a playbook directly (no LLM narration)\n" +
        "- `/plans` — list this session's plans and their statuses\n" +
        "- `/settings context [checkpoint <pct> | compact <pct|none> | reset]` — view or change the context thresholds live\n" +
        "- `/help` — show this list\n\n" +
        "Also available: `/clear`, `/sessions`, `/undo`, `/redo`, `/stop`.";

    private async Task<bool> TryHandleSlashCommandAsync(string text, CancellationToken ct)
    {
        var space = text.IndexOf(' ');
        var cmd = (space < 0 ? text : text[..space]).ToLowerInvariant();
        var args = space < 0 ? "" : text[(space + 1)..].Trim();

        switch (cmd)
        {
            case "/help":
                await OnTextDeltaAsync(SlashHelpText());
                await _writer.WriteEventAsync("done", new { });
                return true;

            case "/settings":
            case "/config":
            {
                var (reply, _) = OpenMono.Commands.SettingsCommand.Run(
                    args.Split(' ', StringSplitOptions.RemoveEmptyEntries), _loopFactory.Config,
                    _acpSession.State.ContextSizeOr(_loopFactory.Config.Llm.ContextSize), _acpSession.State.Meta.ToolDefTokens);
                await OnTextDeltaAsync("```\n" + reply + "\n```");
                await _writer.WriteEventAsync("done", new { });
                return true;
            }

            case "/mode":
                await Settings.SetPlanModeAsync(!_acpSession.PlanMode, ct);
                await OnModeChangedAsync(_acpSession.PlanMode ? "plan" : "build");
                await OnTextDeltaAsync(_acpSession.PlanMode
                    ? "Switched to **Plan mode** — read-only. I'll investigate and propose a plan before changes."
                    : "Switched to **Build mode** — I can make changes now.");
                await _writer.WriteEventAsync("done", new { });
                return true;

            case "/build":
                await Settings.SetPlanModeAsync(false, ct);
                await OnModeChangedAsync("build");
                await OnTextDeltaAsync("Switched to **Build mode** — I can make changes now.");
                await _writer.WriteEventAsync("done", new { });
                return true;

            case "/think":
            {
                var result = !string.IsNullOrEmpty(args)
                    ? await Settings.SetThinkingAsync(args, ct)
                    : await Settings.CycleThinkingAsync(ct: ct);
                if (!result.Applied && result.Error is not null)
                    await OnTextDeltaAsync(result.Error);
                else
                {
                    var level = _acpSession.State.Meta.ThinkingLevel;
                    await OnTextDeltaAsync(level == "off"
                        ? "**Thinking: OFF** — fast direct responses"
                        : $"**Thinking: {(level ?? "off").ToUpperInvariant()}** — {ThinkingLevels.Describe(level ?? "off")}");
                    await EmitThinkingChangedAsync();
                }
                await _writer.WriteEventAsync("done", new { });
                return true;
            }

            case "/compact":
            {
                var llm = ResolveLlmClient();
                var loop = _loopFactory.Create(llm, _acpSession.State, this, _interaction, _acpSession.Store,
                    popPendingModeAction: _acpSession.PopPendingModeAction,
            reasoningProfile: () => Settings.ReasoningProfile);
                var before = _acpSession.State.Messages.Count;
                await loop.RunManualCompactionAsync(string.IsNullOrWhiteSpace(args) ? null : args, ct);
                var after = _acpSession.State.Messages.Count;
                await OnTextDeltaAsync(after < before
                    ? $"Compacted {before} → {after} messages."
                    : "Nothing to compact — conversation too short or already compact.");
                await _writer.WriteEventAsync("done", new { });
                return true;
            }

            case "/plan":
                _acpSession.PlanMode = true;
                await OnModeChangedAsync("plan");
                if (args.Length > 0)
                {
                    await SubmitUserMessageAsync(ModeInstructions.PlanTask(args), null, ct);
                }
                else
                {
                    await OnTextDeltaAsync("Switched to **Plan mode** — read-only. Tell me what to plan and I'll propose a plan for your approval.");
                    await _writer.WriteEventAsync("done", new { });
                }
                return true;

            case "/playbook":
                await RunPlaybookDirectAsync(args, ct);
                return true;

            case "/plans":
            {
                var plans = _acpSession.State.Meta.Plans;
                if (plans.Count == 0)
                {
                    await OnTextDeltaAsync("No plans yet this session — use `/plan [task]` to get one.");
                    await _writer.WriteEventAsync("done", new { });
                    return true;
                }
                var sb = new StringBuilder("**Plans this session** (newest first):\n");
                var i = 1;
                foreach (var p in plans.OrderByDescending(p => p.CreatedAtUtc))
                {
                    var title = p.Content.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0)?.TrimStart('#', ' ') ?? "(untitled)";
                    if (title.Length > 70) title = title[..69] + "…";
                    var current = p.Id == _acpSession.State.Meta.LastPlanId ? " *(latest)*" : "";
                    sb.AppendLine($"{i++}. **{p.Status}** · {p.CreatedAtUtc.ToLocalTime():g} · {title}{current}");
                }
                sb.AppendLine("\nAsk me to open one and I'll re-print it.");
                await OnTextDeltaAsync(sb.ToString());
                await _writer.WriteEventAsync("done", new { });
                return true;
            }

            default:
                return false;
        }
    }

    private async Task SubmitUserMessageAsync(string userText, IReadOnlyList<ContentPart>? imageParts, CancellationToken ct)
    {
        // A fresh user message is genuine new direction: it acknowledges any pending
        // escalation barrier (same rule as interactive RunTurnAsync).
        _acpSession.State.Meta.AwaitingEscalationAck = false;
        // A new user message also abandons any outstanding consent modal: answering a
        // pause goes through the permission-response path, never here. Dropping the
        // abandoned pauses (pending TCS + in-flight permission id + queue) prevents an
        // unanswered prompt from permanently blocking every later permission request.
        _acpSession.CancelAllPending();
        // Ensure system prompt is set on first message
        if (_acpSession.Messages.Count == 0 || _acpSession.Messages[0].Role != MessageRole.System)
        {
            // Build the full system prompt with playbooks, memory, and git context
            if (_cachedSystemPrompt == null)
            {
                Log.Info($"[OMA_SYSTEMPROMPT] Building full system prompt for session {_acpSession.Id}");
                _cachedSystemPrompt = await SystemPrompt.BuildAsync(
                    _loopFactory.Config,
                    _memoryStore,
                    _playbookRegistry);
                Log.Info($"[OMA_SYSTEMPROMPT] System prompt built: {_cachedSystemPrompt.Length} chars, {(_playbookRegistry?.All.Count ?? 0)} playbooks included");
            }

            // Host mode: pair with the host daemon when the launcher injected
            // the host env. The standing orders reach the model through the
            // session-state notice, not the system prompt.
            var gateway = await HostGatewayBootstrap.GetOrCreateAsync(_acpSession.State, ct);
            if (gateway is not null)
            {
                _acpSession.State.Meta.HostEnabled = true;
                Log.Info($"[OMA_SYSTEMPROMPT] Host mode ON for ACP session {_acpSession.Id} at {gateway.BaseUrl}");
            }

            Log.Info($"[OMA_SYSTEMPROMPT] Session {_acpSession.Id}: Adding system prompt ({_cachedSystemPrompt.Length} chars). Messages before: {_acpSession.Messages.Count}");
            _acpSession.Messages.Insert(0, new Message
            {
                Role = MessageRole.System,
                Content = _cachedSystemPrompt
            });
            Log.Info($"[OMA_SYSTEMPROMPT] System prompt added. Messages after: {_acpSession.Messages.Count}. First message is System: {_acpSession.Messages[0].Role == MessageRole.System}");
        }
        else
        {
            Log.Info($"[OMA_SYSTEMPROMPT] System prompt already present in message history, not adding again");
        }

        // Transform relative @ file references to absolute paths (e.g., @file.md → @/workspace/file.md)
        var transformedText = FileReferenceResolver.TransformRelativeReferences(userText, _loopFactory.Config.WorkingDirectory);

        // Vision gate (mirrors ConversationLoop.RunTurnAsync): an image can only be sent
        // to the model when it can see it. Otherwise keep the turn going with a text
        // note in place of each image and tell the user, instead of dropping the turn.
        if (imageParts is { Count: > 0 } && !_loopFactory.Config.VisionEnabled)
        {
            var dropped = imageParts.Count(p => p is ImagePart);
            imageParts = [.. ModelVision.ReplaceImages(imageParts)];
            var warning = "\u26a0 Image attached but vision is not enabled \u2014 it was not sent; the model only got a note that an image was attached. Enable it with: openmono config set inference.vision_enabled true (the inference server must serve a vision-capable model, i.e. llama-server needs --mmproj).";
            await _writer.WriteEventAsync("text_delta", new { content = warning + "\n\n" });
            Log.Info($"[OMA_VISION] Session {_acpSession.Id}: {dropped} image(s) attached but vision disabled \u2014 replaced by a text note.");
        }

        _acpSession.Messages.Add(new Message
        {
            Role = MessageRole.User,
            Content = imageParts is { Count: > 0 }
                ? $"[{imageParts.Count} image(s)] {transformedText}"
                : transformedText,
            ContentParts = imageParts is { Count: > 0 }
                ? [new TextPart(transformedText), ..imageParts]
                : null
        });

        _acpSession.TurnCount++;
        Log.Info($"[OMA_TURN] Session {_acpSession.Id} turn {_acpSession.TurnCount}: Processing message with {_acpSession.Messages.Count} total messages (first is System: {_acpSession.Messages[0].Role == MessageRole.System})");
        await DriveLoopAsync(ct);
    }

    /// <summary>
    /// Label identifying the model for the current turn, matching the webview
    /// chip's format ("backend · model") so a history divider reads the same as
    /// the live one. Null when neither backend nor model is set.
    /// </summary>
    private string? ModelLabelForHistory()
    {
        var backend = _acpSession.State.ActiveBackend;
        var model = _acpSession.State.Model;
        if (!string.IsNullOrWhiteSpace(backend) && !string.IsNullOrWhiteSpace(model))
            return $"{backend} · {model}";
        return string.IsNullOrWhiteSpace(model) ? null : model;
    }

    /// <summary>
    /// Deterministic <c>/playbook &lt;name&gt; [args]</c> execution: runs the
    /// Playbook tool directly without involving the outer LLM loop (the model still
    /// runs inside the playbook's own steps). Emits <c>tool_start/tool_end</c> via
    /// the normal executor path, then <c>done</c>. Permission / missing-param
    /// pauses surface as SSE pause events and resume through the standard
    /// <c>playbookPermission</c> / <c>user_input</c> flow.
    /// </summary>
    private async Task RunPlaybookDirectAsync(string args, CancellationToken ct)
    {
        // Explicit invocation is new direction: clear any pending escalation barrier so the
        // fresh run's own tool calls flow. (Model-driven continuations never pass through
        // here — only typed slash commands — so this cannot lift the block for freelancing.)
        _acpSession.State.Meta.AwaitingEscalationAck = false;
        var (name, playbookArgs, resume) = PlaybookArgParser.SplitCommandTail(args);
        if (string.IsNullOrEmpty(name))
        {
            var available = _playbookRegistry is { All.Count: > 0 }
                ? string.Join(", ", _playbookRegistry.All.Select(p => p.Name))
                : "(no playbooks registered)";
            await OnTextDeltaAsync($"Usage: `/playbook <name> [--resume] [--key=value...]`\nAvailable: {available}");
            await _writer.WriteEventAsync("done", new { });
            return;
        }

        if (_playbookRegistry?.Resolve(name) is null)
        {
            var available = _playbookRegistry is { All.Count: > 0 }
                ? string.Join(", ", _playbookRegistry.All.Select(p => p.Name))
                : "(no playbooks registered)";
            await OnTextDeltaAsync($"Playbook '{name}' not found. Available: {available}");
            await _writer.WriteEventAsync("done", new { });
            return;
        }

        var sessionState = _acpSession.State;
        sessionState.Meta.TokenTracker ??= new TokenTracker();
        using var loop = _loopFactory.Create(ResolveLlmClient(), sessionState, sink: this, interaction: _interaction, store: _acpSession.Store,
            popPendingModeAction: _acpSession.PopPendingModeAction,
            reasoningProfile: () => Settings.ReasoningProfile);
        try
        {
            var result = await loop.ExecutePlaybookDirectAsync(name, playbookArgs, resume, ct);
            await OnTextDeltaAsync(result.IsError
                ? $"Playbook '{name}' failed: {TruncateForUi(result.ContentForModel, 2000)}"
                : TruncateForUi(result.ContentForModel, 4000));
            await _writer.WriteEventAsync("done", new { });
        }
        catch (PendingUserResponseException)
        {
            // Permission / input pause emitted its SSE event; stream stays open.
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            await _writer.WriteEventAsync("error", new { message = e.Message });
        }
    }

    private static string TruncateForUi(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s ?? "" : s[..max] + "...";

    public async Task ResumeWithPermissionAsync(JsonElement payload, CancellationToken ct)
    {
        var id = payload.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("permission_response missing `id`");
        var decision = payload.TryGetProperty("decision", out var dEl) ? dEl.GetString() : null;
        var allow = string.Equals(decision, "allow", StringComparison.Ordinal);

        // SCOPE-AWARE PERMISSION HANDLING
        // ─────────────────────────────────────────────────────────
        // scope: "session" → cache the decision for the entire session
        //   - Tool will not be re-prompted for this type in this session
        //   - Stored in _acpSession.RememberPermission(contextKey, allow, "session")
        //
        // scope: "once" → decision applies to only this invocation
        //   - For allow: temporary grant, forgotten after execution
        //   - For deny: temporary rejection
        //
        // Default: "once" if not specified by extension
        var scope = (payload.TryGetProperty("scope", out var sEl) ? sEl.GetString() : null) ?? "once";

        // ELEVATED (root) permission pause: an allow must carry the user's
        // sudo password. It is verified against the host daemon BEFORE the
        // pause resolves; a wrong password re-enters this SAME pause (attempt
        // event, pause stays pending, conversation loop stays suspended) so
        // the model never continues mid-prompt. A verified password is handed
        // to the HostExec tool through a one-shot registry entry; a terminal
        // failure is handed over as a refusal reason so the tool reports the
        // precise outcome instead of a generic "user denied".
        var password = payload.TryGetProperty("password", out var pwEl) && pwEl.ValueKind == JsonValueKind.String
            ? pwEl.GetString()
            : null;
        var elevated = _acpSession.IsPauseElevated(id);
        if (elevated)
        {
            // An elevated (sudo) decision is one-shot by design: PermissionEngine
            // lets ONLY a GrantScope.Once grant cover an as_root call, so a client
            // sending scope:"session" would store a grant that never matches and
            // the resumed exec would re-prompt forever. Collapse it to "once".
            scope = "once";
            if (!allow)
            {
                HostElevationRegistry.Clear(_acpSession.Id);
            }
            else
            {
                string? elevationFailure = null;
                var gateway = HostGatewayRegistry.Get(_acpSession.Id);
                if (gateway is null)
                {
                    elevationFailure =
                        "Host pairing disappeared before the sudo password could be verified, so the command " +
                        "did NOT run. Do NOT retry — ask the user to re-pair (Host toggle / /host on).";
                }
                else
                {
                    var verdict = await gateway.VerifySudoPasswordAsync(asRoot: true, password ?? "", ct);
                    if (verdict.Ok && !string.IsNullOrEmpty(password))
                    {
                        HostElevationRegistry.Attach(_acpSession.Id, ElevationGrant.Verified(password));
                        // Tell the client the password verified BEFORE the pause
                        // resolves: the webview closes its modal and swaps the
                        // attempt banner to a success state while the command
                        // starts, instead of sitting on the last error until
                        // the whole turn finishes.
                        var attemptNo = (_acpSession.LookupSudoAttemptState(id)?.SudoAttempt ?? 0) + 1;
                        await _writer.WriteEventAsync("permission_attempt", new
                        {
                            id,
                            ok = true,
                            attempt = attemptNo,
                            max = SudoAttemptFlow.MaxAttempts,
                        });
                        Utils.Log.Info(
                            $"[OMA_SUDO] permission pause {id}: password verified on attempt {attemptNo}; " +
                            "elevation grant attached");
                    }
                    else if (verdict.Error == "password_failure")
                    {
                        _acpSession.TouchPauseActivity(id);
                        var priorAttempt = _acpSession.LookupSudoAttemptState(id);
                        var nextAttempt = (priorAttempt?.SudoAttempt ?? 0) + 1;
                        _acpSession.RecordSudoAttempt(id, nextAttempt, null);

                        if (nextAttempt < SudoAttemptFlow.MaxAttempts)
                        {
                            await _writer.WriteEventAsync("permission_attempt", new
                            {
                                id,
                                ok = false,
                                attempt = nextAttempt,
                                max = SudoAttemptFlow.MaxAttempts,
                            });
                            Utils.Log.Info(
                                $"[OMA_SUDO] permission pause {id}: attempt {nextAttempt}/{SudoAttemptFlow.MaxAttempts} " +
                                "failed; pause remains pending");
                            return; // pause stays pending — no loop resume, no card churn
                        }

                        elevationFailure =
                            $"sudo authentication failed after {SudoAttemptFlow.MaxAttempts} attempts " +
                            "(any password material was wiped): the command did NOT run. Do NOT retry this call. " +
                            "Ask the user to check their sudo setup, or re-send without \"as_root\": true.";
                    }
                    else
                    {
                        elevationFailure =
                            $"Sudo elevation is unavailable on this host: {verdict.Output} The command did NOT run. " +
                            "Do NOT retry — tell the user, or re-send without \"as_root\": true.";
                    }
                }

                if (elevationFailure is not null)
                {
                    // Terminal failure: emit a closing attempt event BEFORE the
                    // pause resolves. Without it the client's consent modal sits
                    // on the last error (or spins on "waiting") while the turn
                    // resumes underneath — a correct-looking card for a command
                    // that will never run. terminal:true tells the webview to
                    // close now and render the outcome as refused.
                    var terminalAttempt = _acpSession.LookupSudoAttemptState(id)?.SudoAttempt ?? 0;
                    await _writer.WriteEventAsync("permission_attempt", new
                    {
                        id,
                        ok = false,
                        terminal = true,
                        attempt = terminalAttempt == 0 ? 1 : terminalAttempt,
                        max = SudoAttemptFlow.MaxAttempts,
                    });
                    // Never run the command, but let the tool itself refuse so
                    // the model receives this exact reason (not "user denied").
                    allow = true;
                    HostElevationRegistry.Attach(_acpSession.Id, ElevationGrant.Failed(elevationFailure));
                }
            }
        }

        var ctx = _acpSession.LookupPauseContext(id)
            ?? throw new InvalidOperationException($"permission_response for unknown or already-resolved pause id: {id}");
        if (ctx.Kind != PendingResponseKind.Permission)
            throw new InvalidOperationException($"pause {id} is not a Permission pause (was {ctx.Kind})");

        if (!_acpSession.TryResolvePause(id, new AcpPermissionResponse(allow)))
            throw new InvalidOperationException($"failed to resolve pause id: {id}");

        // === Scope handling ===
        // "session" → cache the decision so this tool is not re-prompted this session.
        // "once"    → for an allow, seed a TEMPORARY grant so the resumed execution does
        //             not re-prompt, then forget it (below) so a later call prompts again.
        var isCaching = string.Equals(scope, "session", StringComparison.Ordinal);
        _acpSession.Store.Remember(ctx.ContextKey, allow, GrantScopeExtensions.FromWireString(scope));

        Log.Info($"[OMA_PERM] Resolved: id={id} decision={decision} scope={scope} caching={isCaching} contextKey={ctx.ContextKey}");

        // Clear the in-flight marker BEFORE re-driving pending tool calls. The
        // next unanswered tool in the batch calls RequestPermissionAsync during
        // ResolvePendingToolCallsAsync; if the slot still named THIS id, that
        // request would queue silently (no card) and the pending-pause throw
        // would skip the dequeue below entirely — the turn deadlocks with a
        // tool stuck awaiting a permission the user was never asked for.
        _acpSession.ClearPermissionInFlight(id);

        // Execute-on-resume: actually run (or, if denied, refuse) the pending tool call and
        // feed the REAL result back to the model. This replaces the old "re-issue the tool
        // call" handshake, which never executed the tool (file unwritten) and let the model
        // hallucinate success from a bare "permission granted" message.
        // Uses shared session state; modifications are persisted automatically.
        var sessionState = _acpSession.State;
        sessionState.Meta.TokenTracker ??= new TokenTracker();
        using var loop = _loopFactory.Create(ResolveLlmClient(), sessionState, sink: this, interaction: _interaction, store: _acpSession.Store,
            popPendingModeAction: _acpSession.PopPendingModeAction,
            reasoningProfile: () => Settings.ReasoningProfile);
        try
        {
            try
            {
                await loop.ResolvePendingToolCallsAsync(allow, ct);
            }
            finally
            {
                // Strict "once": the temporary grant only ever covers the resumed
                // execution — UNLESS the resumed tool call then paused mid-body for
                // a SECRET (use-time SSH passphrase). In that case the permission
                // grant must survive so the secret-resume can re-drive the same
                // call without a redundant permission card.
                if (!isCaching && !_acpSession.HasPendingSecret())
                    _acpSession.Store.Forget(ctx.ContextKey);
                else if (!isCaching)
                    _acpSession.PreservedGrant = (ctx.ContextKey, false);
            }

            // Check if there are queued permissions to process
            var nextQueued = _acpSession.DequeueNextPermission();
            if (nextQueued.HasValue)
            {
                var next = nextQueued.Value;
                Log.Info($"[OMA_PERM_QUEUE] Processing next queued permission: id={next.Id} tool={next.ToolName}");

                // Register the next permission pause. Use the ORIGINAL contextKey
                // carried on the queue entry — an elevated entry must keep its
                // ":elevated" suffix so its one-shot grant can't clobber the
                // plain HostExec session grant.
                var nextTcs = _acpSession.RegisterPause(next.Id, PendingResponseKind.Permission,
                    next.ContextKey ?? AcpUserInteractionForwarder.PermissionContextKey(next.ToolName, next.Summary));
                if (next.Elevated) _acpSession.MarkPauseElevated(next.Id);

                // Emit the next permission_request (elevated fields included so a
                // queued root-execution card keeps its password channel).
                await _writer.WriteEventAsync("permission_request", new
                {
                    id = next.Id,
                    tool = next.ToolName,
                    summary = next.Summary,
                    dangerous = next.Dangerous,
                    elevated = next.Elevated,
                    needs_password = next.Elevated,
                    command = next.Command,
                });

                // Alert the user in case they've switched away from this agent's tab.
                DesktopNotifier.Alert(
                    "OpenMono — permission needed",
                    $"The agent needs your permission to run {next.ToolName}.");

                // Don't continue turn yet - wait for response to this new permission
                return;
            }

            await loop.ContinueTurnAsync(ct);
            await _writer.WriteEventAsync("done", new { });
        }
        catch (PendingUserResponseException)
        {
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            await _writer.WriteEventAsync("error", new { message = e.Message });
        }
    }

    public async Task ResumeWithUserInputAsync(JsonElement payload, CancellationToken ct)
    {
        var id = payload.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("user_input_response missing `id`");
        var value = payload.TryGetProperty("value", out var vEl) ? vEl.GetString() : null;

        var ctx = _acpSession.LookupPauseContext(id)
            ?? throw new InvalidOperationException($"user_input_response for unknown or already-resolved pause id: {id}");
        if (ctx.Kind != PendingResponseKind.UserInput)
            throw new InvalidOperationException($"pause {id} is not a UserInput pause (was {ctx.Kind})");

        var resolvedValue = value ?? "";

        if (!_acpSession.TryResolvePause(id, new AcpUserInputResponse(resolvedValue)))
            throw new InvalidOperationException($"failed to resolve pause id: {id}");

        // No general user-input caching: each free-form question prompts fresh.
        AppendSyntheticToolMessages(resolvedValue);

        // A user_input answer is genuine user direction.
        _acpSession.State.Meta.AwaitingEscalationAck = false;
        await DriveLoopAsync(ct);
    }

    /// <summary>
    /// Resume a SECRET pause (use-time SSH key passphrase) — the git analogue of the
    /// elevated-sudo password flow. The submitted passphrase is verified with
    /// ssh-keygen BEFORE the pause resolves; a wrong passphrase re-enters the SAME
    /// pause (attempt event, pause stays pending, the model never continues
    /// mid-prompt); a terminal failure attaches a Refused grant so the re-driven
    /// Bash tool reports the honest reason. A verified passphrase is attached to the
    /// session-scoped SessionSecretRegistry (never logged/persisted) and the same
    /// tool call is re-driven with the permission grant preserved.
    /// </summary>
    public async Task ResumeWithSecretAsync(JsonElement payload, CancellationToken ct)
    {
        var id = payload.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("secret_response missing `id`");

        var ctx = _acpSession.LookupPauseContext(id)
            ?? throw new InvalidOperationException($"secret_response for unknown or already-resolved pause id: {id}");
        if (ctx.Kind != PendingResponseKind.Secret)
            throw new InvalidOperationException($"pause {id} is not a Secret pause (was {ctx.Kind})");

        var secretCtx = _acpSession.LookupSecretContext(id)
            ?? throw new InvalidOperationException($"secret pause {id} is missing its key/profile context");
        var (keyPath, profile) = secretCtx;

        var passphrase = payload.TryGetProperty("password", out var pwEl) && pwEl.ValueKind == JsonValueKind.String
            ? pwEl.GetString()
            : null;

        // The user cancelled the modal (no value at all) — terminal refusal.
        if (passphrase is null)
        {
            SessionSecretRegistry.Attach(_acpSession.Id, profile, SshPassphraseGrant.Refused(
                $"The user dismissed the SSH key passphrase prompt for profile '{profile}' (no passphrase was " +
                "submitted). The git command did NOT run. Do NOT retry this call — ask the user how to proceed, " +
                "or switch git profiles."));
            await _writer.WriteEventAsync("secret_attempt", new
            {
                id, ok = false, terminal = true, attempt = 1, max = SshPassphraseFlow.MaxAttempts,
            });
            await ResolveSecretPauseAndResumeAsync(id, ct);
            return;
        }

        // Verify the submitted passphrase against the key with ssh-keygen.
        var verified = GitAuthApplier.VerifyPassphrase(keyPath, passphrase);
        if (verified)
        {
            SessionSecretRegistry.Attach(_acpSession.Id, profile, SshPassphraseGrant.Unlocked(passphrase));
            var attemptNo = (_acpSession.LookupSudoAttemptState(id)?.SudoAttempt ?? 0) + 1;
            await _writer.WriteEventAsync("secret_attempt", new
            {
                id, ok = true, attempt = attemptNo, max = SshPassphraseFlow.MaxAttempts,
            });
            Utils.Log.Info(
                $"[OMA_GITPASS] secret pause {id}: passphrase verified on attempt {attemptNo}; " +
                "session-scoped unlock attached");
            await ResolveSecretPauseAndResumeAsync(id, ct);
            return;
        }

        // Wrong passphrase: bump the attempt counter; re-enter the SAME pause unless
        // we have exhausted MaxAttempts.
        _acpSession.TouchPauseActivity(id);
        var nextAttempt = (_acpSession.LookupSudoAttemptState(id)?.SudoAttempt ?? 0) + 1;
        _acpSession.RecordSudoAttempt(id, nextAttempt, null);

        if (nextAttempt < SshPassphraseFlow.MaxAttempts)
        {
            await _writer.WriteEventAsync("secret_attempt", new
            {
                id, ok = false, attempt = nextAttempt, max = SshPassphraseFlow.MaxAttempts,
            });
            Utils.Log.Info(
                $"[OMA_GITPASS] secret pause {id}: attempt {nextAttempt}/{SshPassphraseFlow.MaxAttempts} " +
                "failed; pause remains pending");
            return; // pause stays pending — no loop resume, no card churn
        }

        SessionSecretRegistry.Attach(_acpSession.Id, profile, SshPassphraseGrant.Refused(
            $"SSH key unlock failed after {SshPassphraseFlow.MaxAttempts} attempts for profile '{profile}' — the " +
            "git command did NOT run and any passphrase material was wiped. Do NOT retry this call. Ask the user " +
            "to re-check the key, or switch git profiles."));
        await _writer.WriteEventAsync("secret_attempt", new
        {
            id, ok = false, terminal = true, attempt = nextAttempt, max = SshPassphraseFlow.MaxAttempts,
        });
        await ResolveSecretPauseAndResumeAsync(id, ct);
    }

    /// <summary>Resolve a Secret pause and re-drive the suspended Bash call with the
    /// preserved permission grant, so the unlock is consumed by the very command that
    /// triggered the prompt (mirrors the elevated-sudo permission resume).</summary>
    private async Task ResolveSecretPauseAndResumeAsync(string id, CancellationToken ct)
    {
        if (!_acpSession.TryResolvePause(id, new AcpSecretResponse()))
            throw new InvalidOperationException($"failed to resolve secret pause id: {id}");

        var sessionState = _acpSession.State;
        sessionState.Meta.TokenTracker ??= new TokenTracker();
        var preserved = _acpSession.PreservedGrant;
        _acpSession.PreservedGrant = null;

        using var loop = _loopFactory.Create(ResolveLlmClient(), sessionState, sink: this, interaction: _interaction, store: _acpSession.Store,
            popPendingModeAction: _acpSession.PopPendingModeAction,
            reasoningProfile: () => Settings.ReasoningProfile);
        try
        {
            // Re-drive the suspended Bash call. Its permission grant was deliberately
            // NOT forgotten when it paused for this secret, so the store still covers
            // it; in the rare case the entry is gone, seed a temporary "once" grant so
            // this execution does not re-prompt. A non-caching ("once") grant is then
            // forgotten after the re-drive exactly like the normal permission resume,
            // so it cannot wrongly auto-allow a later Bash call; a session grant stays.
            var preserveKey = preserved?.ContextKey;
            var preserveWasOnce = preserved is not null && !preserved.Value.IsCaching;
            var seeded = preserveWasOnce
                && _acpSession.Store.TryResolve(preserveKey!) is not { Allow: true };
            if (seeded)
                _acpSession.Store.Remember(preserveKey!, true, GrantScope.Once);

            try
            {
                await loop.ResolvePendingToolCallsAsync(true, ct);
            }
            finally
            {
                if (preserveWasOnce)
                    _acpSession.Store.Forget(preserveKey!);
            }

            var nextQueued = _acpSession.DequeueNextPermission();
            if (nextQueued.HasValue)
            {
                var next = nextQueued.Value;
                var nextTcs = _acpSession.RegisterPause(next.Id, PendingResponseKind.Permission,
                    next.ContextKey ?? AcpUserInteractionForwarder.PermissionContextKey(next.ToolName, next.Summary));
                if (next.Elevated) _acpSession.MarkPauseElevated(next.Id);
                await _writer.WriteEventAsync("permission_request", new
                {
                    id = next.Id,
                    tool = next.ToolName,
                    summary = next.Summary,
                    dangerous = next.Dangerous,
                    elevated = next.Elevated,
                    needs_password = next.Elevated,
                    command = next.Command,
                });
                return;
            }

            await loop.ContinueTurnAsync(ct);
            await _writer.WriteEventAsync("done", new { });
        }
        catch (PendingUserResponseException)
        {
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            await _writer.WriteEventAsync("error", new { message = e.Message });
        }
    }

    public async Task ResumeWithPlanDecisionAsync(string decision, string? planId, CancellationToken ct)
    {
        // Stale-card guard: only the newest plan accepts a decision. A click on a
        // superseded card (the stacked-plan-cards bug) must not switch modes or
        // drive a turn. Legacy clients omit planId and act on the newest plan.
        var target = planId is null
            ? _acpSession.State.Meta.Plans.LastOrDefault(p => p.Status == PlanStatus.Pending)
            : _acpSession.State.Meta.Plans.LastOrDefault(p => p.Id == planId);
        if (planId is not null && (target is null || target.Status != PlanStatus.Pending))
        {
            Log.Info($"[OMA_PLAN] stale plan_decision id={planId} (current={_acpSession.State.Meta.LastPlanId}) — ignored");
            await _writer.WriteEventAsync("done", new { });
            return;
        }

        var (implement, autoApprove, instruction) = ModeInstructions.ResolvePlanDecision(decision);

        if (target is not null)
        {
            target.Status = implement ? PlanStatus.Implementing : PlanStatus.KeptPlanning;
            target.DecidedAtUtc = DateTime.UtcNow;
        }

        if (!implement)
        {
            // "Keep planning" — stay in Plan mode; the user will refine via a normal message.
            Log.Info($"[OMA_MODE] plan_decision='{decision}' → keep planning (no change)");
            await _writer.WriteEventAsync("done", new { });
            return;
        }

        // Deterministic implement: flip to Build, set gating, tell the UI, then drive the turn.
        _acpSession.PlanMode = false;
        _acpSession.AutoApproveWrites = autoApprove;
        await OnModeChangedAsync("build");
        Log.Info($"[OMA_MODE] plan_decision='{decision}' → BUILD, autoApproveWrites={autoApprove}");

        _acpSession.Messages.Add(new Message { Role = MessageRole.User, Content = instruction });
        _acpSession.TurnCount++;
        await DriveLoopAsync(ct);
    }

    public async Task ResumeWithToggleModeAsync(JsonElement payload, CancellationToken ct)
    {
        var id = payload.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("toggle_mode_response missing `id`");
        var decision = payload.TryGetProperty("decision", out var dEl) ? dEl.GetString() : null;
        var allow = string.Equals(decision, "approve", StringComparison.Ordinal);

        var ctx = _acpSession.LookupPauseContext(id)
            ?? throw new InvalidOperationException($"toggle_mode_response for unknown or already-resolved pause id: {id}");
        if (ctx.Kind != PendingResponseKind.ToggleMode)
            throw new InvalidOperationException($"pause {id} is not a ToggleMode pause (was {ctx.Kind})");

        if (!_acpSession.TryResolvePause(id, new AcpPermissionResponse(allow)))
            throw new InvalidOperationException($"failed to resolve pause id: {id}");

        // Remember the decision so the tool doesn't re-prompt if resumed
        _acpSession.Store.Remember(ctx.ContextKey, allow, OpenMono.Permissions.GrantScope.Session);

        if (!allow)
        {
            // User declined to switch mode
            Log.Info($"[OMA_MODE] toggle_mode_request denied by user");
            await _writer.WriteEventAsync("done", new { });
            return;
        }

        // User approved mode switch: flip to Build and re-execute the pending tool call
        _acpSession.PlanMode = false;
        await OnModeChangedAsync("build");
        Log.Info($"[OMA_MODE] User approved mode switch to BUILD for playbook");

        var sessionState = _acpSession.State;
        sessionState.Meta.TokenTracker ??= new TokenTracker();
        using var loop = _loopFactory.Create(ResolveLlmClient(), sessionState, sink: this, interaction: _interaction, store: _acpSession.Store,
            popPendingModeAction: _acpSession.PopPendingModeAction,
            reasoningProfile: () => Settings.ReasoningProfile);
        try
        {
            await loop.ResolvePendingToolCallsAsync(true, ct);
            await loop.ContinueTurnAsync(ct);
            await _writer.WriteEventAsync("done", new { });
        }
        catch (PendingUserResponseException)
        {
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            await _writer.WriteEventAsync("error", new { message = e.Message });
        }
    }

    public async Task ResumeWithPlaybookApprovalAsync(JsonElement payload, CancellationToken ct)
    {
        var id = payload.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("playbook_permission_response missing `id`");
        var decision = payload.TryGetProperty("decision", out var dEl) ? dEl.GetString() : null;
        var allow = string.Equals(decision, "allow", StringComparison.Ordinal);

        Log.Info($"[OMA_PLAYBOOK] ResumeWithPlaybookApprovalAsync: received approval id={id} decision={decision}");

        var ctx = _acpSession.LookupPauseContext(id);
        if (ctx is null)
        {
            Log.Error($"[OMA_PLAYBOOK] ResumeWithPlaybookApprovalAsync: pause not found id={id}");
            throw new InvalidOperationException($"playbook_permission_response for unknown or already-resolved pause id: {id}");
        }

        if (ctx.Value.Kind != PendingResponseKind.PlaybookApproval)
        {
            Log.Error($"[OMA_PLAYBOOK] ResumeWithPlaybookApprovalAsync: wrong pause kind id={id} kind={ctx.Value.Kind}");
            throw new InvalidOperationException($"pause {id} is not a PlaybookApproval pause (was {ctx.Value.Kind})");
        }

        // Resolve the pause — the awaiting RequestPlaybookApprovalAsync will return with this decision
        Log.Info($"[OMA_PLAYBOOK] ResumeWithPlaybookApprovalAsync: resolving pause id={id}");
        var resolved = _acpSession.TryResolvePause(id, new AcpPermissionResponse(allow));
        Log.Info($"[OMA_PLAYBOOK] ResumeWithPlaybookApprovalAsync: pause resolved result={resolved} id={id}");

        if (!resolved)
            throw new InvalidOperationException($"failed to resolve pause id: {id}");

        // Cache the approval decision so RequestPlaybookApprovalAsync finds it
        // when the pending PlaybookTool is re-executed
        _acpSession.Store.Remember(ctx.Value.ContextKey, allow, OpenMono.Permissions.GrantScope.Session);

        // Execute the pending PlaybookTool with the approval decision.
        // Same pattern as FileWrite: find the pending tool call, execute it,
        // capture the result. The tool call gets ONE card with status updates:
        // pause icon → cog → check.
        var sessionState = _acpSession.State;
        sessionState.Meta.TokenTracker ??= new TokenTracker();
        using var loop = _loopFactory.Create(ResolveLlmClient(), sessionState, sink: this, interaction: _interaction, store: _acpSession.Store,
            popPendingModeAction: _acpSession.PopPendingModeAction,
            reasoningProfile: () => Settings.ReasoningProfile);
        try
        {
            try
            {
                await loop.ResolvePendingToolCallsAsync(allow, ct);
            }
            catch (PendingUserResponseException)
            {
                // Playbook triggered a nested pause (e.g., FileWrite permission)
                // Keep SSE stream open for the nested pause
                throw;
            }

            // Continue the turn: agent processes the playbook result
            await loop.ContinueTurnAsync(ct);
            await _writer.WriteEventAsync("done", new { });
        }
        catch (PendingUserResponseException)
        {
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            await _writer.WriteEventAsync("error", new { message = e.Message });
        }
    }

    public void AbortPendingPauses()
    {
        _acpSession.CancelAllPending();
    }



    private async Task DriveLoopAsync(CancellationToken ct)
    {
        var sessionState = _acpSession.State;
        sessionState.Meta.TokenTracker ??= new TokenTracker();

        using var loop = _loopFactory.Create(ResolveLlmClient(), sessionState, sink: this, interaction: _interaction, store: _acpSession.Store,
            popPendingModeAction: _acpSession.PopPendingModeAction,
            reasoningProfile: () => Settings.ReasoningProfile);

        try
        {
            await loop.ContinueTurnAsync(ct);
            await MarkImplementingPlansCompletedAsync(ct);
            await _writer.WriteEventAsync("done", new { });
        }
        catch (PendingUserResponseException)
        {
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            await _writer.WriteEventAsync("error", new { message = e.Message });
        }
    }

    /// <summary>
    /// A plan's Implementing status ends with the turn that implements it. Only
    /// reached on CLEAN completion: permission/input pauses throw earlier and
    /// leave the plan Implementing (a later turn can still finish it), as do
    /// errors and Stop. The newest Implementing plan becomes Completed — a
    /// terminal status — so UIs stop showing a live "implementing" badge after
    /// the work is done. The final assistant message of the turn is stored as
    /// the plan's ImplementationSummary and appended to the plan's saved file,
    /// so the plan keeps a durable record of its outcome.
    /// </summary>
    private async Task MarkImplementingPlansCompletedAsync(CancellationToken ct)
    {
        var finalText = _acpSession.Messages
            .LastOrDefault(m => m.Role == MessageRole.Assistant && !string.IsNullOrWhiteSpace(m.Content))
            ?.Content;
        foreach (var plan in _acpSession.State.Meta.Plans)
        {
            if (plan.Status != PlanStatus.Implementing) continue;
            plan.Status = PlanStatus.Completed;
            if (!string.IsNullOrWhiteSpace(finalText))
                plan.ImplementationSummary = Truncate(finalText, MaxSummaryChars);
            await AppendSummaryToPlanFileAsync(plan, ct);
            Log.Info($"[OMA_PLAN] plan {plan.Id} implementation finished → Completed");
        }
    }

    private const int MaxSummaryChars = 4000;
    private const string SummarySectionHeader = "\n\n## Implementation result\n\n";

    /// <summary>
    /// Appends the ImplementationSummary section to the plan's saved .md file
    /// (idempotent — guarded by the section header so a re-run never duplicates it).
    /// Best-effort: a failure here must not fail the turn.
    /// </summary>
    private async Task AppendSummaryToPlanFileAsync(PlanRecord plan, CancellationToken ct)
    {
        if (plan.Path is null || plan.ImplementationSummary is null) return;
        try
        {
            var fullPath = Path.Combine(_loopFactory.Config.WorkingDirectory, plan.Path);
            if (!File.Exists(fullPath)) return;
            var existing = await File.ReadAllTextAsync(fullPath, ct);
            if (existing.Contains("## Implementation result", StringComparison.Ordinal)) return;
            await File.AppendAllTextAsync(fullPath, SummarySectionHeader + plan.ImplementationSummary + "\n", ct);
        }
        catch (Exception e)
        {
            Log.Error($"[OMA_PLAN] failed to append implementation summary to {plan.Path}: {e.Message}");
        }
    }

    private static string Truncate(string text, int maxChars)
        => text.Length <= maxChars ? text : text[..maxChars] + "\n\n…(truncated)";









    private void AppendSyntheticToolMessages(string resolutionContent)
    {
        var lastAssistant = _acpSession.Messages
            .LastOrDefault(m => m.Role == MessageRole.Assistant && m.ToolCalls is not null);
        if (lastAssistant?.ToolCalls is null || lastAssistant.ToolCalls.Count == 0)
        {
            // If no assistant message with tool calls exists, we're likely resuming from a permission
            // pause before the LLM response was added to history. In this case, create a synthetic
            // assistant message with a generic tool call, then answer it with the resolution.
            Log.Info($"[OMA_SYNTHETIC] No pending tool calls found in history, but permission was resolved. Creating synthetic response to guide LLM.");
            var syntheticCallId = $"synthetic_{Guid.NewGuid().ToString("N")[..12]}";
            _acpSession.Messages.Add(new Message
            {
                Role = MessageRole.Assistant,
                Content = "I'll attempt the operation now that permission has been granted.",
                ToolCalls = [new ToolCall { Id = syntheticCallId, Name = "PendingTool", Arguments = "{}" }]
            });
            _acpSession.Messages.Add(new Message
            {
                Role = MessageRole.Tool,
                ToolCallId = syntheticCallId,
                ToolName = "PendingTool",
                Content = resolutionContent,
            });
            return;
        }

        var alreadyAnswered = _acpSession.Messages
            .Where(m => m.Role == MessageRole.Tool && m.ToolCallId is not null)
            .Select(m => m.ToolCallId!)
            .ToHashSet();

        var first = true;
        foreach (var call in lastAssistant.ToolCalls)
        {
            if (alreadyAnswered.Contains(call.Id)) continue;
            _acpSession.Messages.Add(new Message
            {
                Role = MessageRole.Tool,
                ToolCallId = call.Id,
                ToolName = call.Name,
                Content = first ? resolutionContent : "Execution deferred. Retry to run.",
            });
            first = false;
        }
    }


    public Task OnTextDeltaAsync(string content)
        => _writer.WriteEventAsync("text_delta", new { content });

    public Task OnThinkingDeltaAsync(string content)
        => _writer.WriteEventAsync("thinking_delta", new { content });

    public Task OnToolStartAsync(string callId, string name, string summary, string? arguments = null)
    {
        var payload = new { id = callId, name, summary, arguments };
        if (!string.IsNullOrEmpty(arguments))
            Log.Debug($"[ACP] OnToolStartAsync: {name} with arguments ({arguments.Length} bytes)");
        return _writer.WriteEventAsync("tool_start", payload);
    }

    public Task OnToolStatusAsync(string callId, string status)
        => _writer.WriteEventAsync("tool_status", new { id = callId, status });

    public Task OnToolEndAsync(string callId, string name, bool ok, double durationMs, string? reason = null, string? errorCode = null, int? exitCode = null)
        => _writer.WriteEventAsync("tool_end", new { id = callId, name, ok, duration_ms = durationMs, reason, error_code = errorCode, exit_code = exitCode });

    public Task OnToolResultPreviewAsync(string callId, string preview, string? artifactId)
        => _writer.WriteEventAsync("tool_result_preview", new
        {
            id = callId,
            preview,
            artifact_id = artifactId,
        });

    public Task OnModeChangedAsync(string mode)
    {
        // Keep the ACP session (source of truth) consistent immediately, then notify the UI.
        _acpSession.PlanMode = string.Equals(mode, "plan", StringComparison.OrdinalIgnoreCase);
        return _writer.WriteEventAsync("mode_changed", new { mode });
    }

    public Task OnPlanReadyAsync(string planContent, string? planPath, string planId)
        => _writer.WriteEventAsync("plan_ready", new { id = planId, plan = planContent, plan_path = planPath });

    public Task OnThinkingChangedAsync(string level, bool enabled, string[] levels, string description)
        => _writer.WriteEventAsync("thinking_changed", new
        {
            kind = "thinking",
            status = "changed",
            level = level,
            enabled = enabled,
            levels = levels,
            description = description,
        });

    /// <summary>
    /// Server-advertised reasoning for a model: the capability cache first, keyed
    /// by the endpoint the session actually resolves to (the backend endpoint when
    /// one is active, else the config endpoint), falling back to the global startup
    /// probe result. Same precedence as the conversation loop's per-turn lookup.
    /// </summary>
    private OpenMono.Utils.ServerReasoningInfo? ResolvedServerReasoning(string? model)
    {
        var cfg = _loopFactory.Config;
        var endpoint = _acpSession.State.EffectiveContext?.Endpoint
            ?? _backendRegistry.Get(_acpSession.State.ActiveBackend ?? BackendRegistry.DefaultBackendName)?.Endpoint
            ?? cfg.Llm.Endpoint;
        // One resolver for every surface: the capability cache for this endpoint+model, and
        // the startup probe only when this session is on the default endpoint.
        return OpenMono.Llm.ReasoningResolver.Info(cfg, endpoint, model);
    }

    private Task EmitThinkingChangedAsync()
    {
        var sessionModel = _acpSession.State.Model ?? _loopFactory.Config.Llm.Model;
        var profile = ModelReasoningProfile.Resolve(sessionModel, ResolvedServerReasoning(sessionModel));
        var level = _acpSession.State.Meta.ThinkingLevel ?? profile.DefaultLevel;
        var enabled = _acpSession.State.Meta.ThinkingLevel is null
            ? profile.DefaultEnabled && profile.DefaultLevel != "off"
            : _acpSession.State.Meta.ThinkingEnabled;
        var levels = profile.Levels;
        var description = profile.Kind != ReasoningKind.None ? ThinkingLevels.Describe(level) : "";
        return OnThinkingChangedAsync(level, enabled, levels, description);
    }

    public async Task OnCompactionStartedAsync(string reason, int promptTokens)
    {
        await _writer.WriteEventAsync("compaction_started", new
        {
            kind = "compaction",
            status = "started",
            title = "Compacting context",
            reason = reason,
            prompt_tokens = promptTokens,
        });
        await _writer.WriteEventAsync("compacting", new { });
    }

    public Task OnCompactionAsync(int messagesCompressed, double durationSeconds, int checkpointIndex, string? summaryText = null, string? reason = null, int messagesBefore = 0, int messagesAfter = 0, int tokensBefore = 0, int tokensAfter = 0, int chunks = 1)
    {
        var reductionPct = tokensBefore > 0 ? 100 - (tokensAfter * 100 / tokensBefore) : 0;
        var reasonTag = string.IsNullOrWhiteSpace(reason) ? "" : reason == "manual" ? " (manual)" : " (auto)";
        return _writer.WriteEventAsync("compaction", new
        {
            kind = "compaction",
            status = "done",
            title = $"Compacted {messagesBefore} → {messagesAfter} messages (−{reductionPct}%){reasonTag}",
            reduction_pct = reductionPct,
            messages_compressed = messagesCompressed,
            duration_seconds = durationSeconds,
            checkpoint_index = checkpointIndex,
            messages_before = messagesBefore,
            messages_after = messagesAfter,
            tokens_before = tokensBefore,
            tokens_after = tokensAfter,
            summary_text = summaryText,
            reason = reason,
            chunks = chunks,
        });
    }

    public Task OnCheckpointStartedAsync(string trigger, int promptTokens)
        => _writer.WriteEventAsync("checkpoint_started", new
        {
            kind = "checkpoint",
            status = "started",
            title = "Checkpointing context",
            trigger = trigger,
            prompt_tokens = promptTokens,
        });

    public Task OnCheckpointAsync(int messagesCompressed, double durationSeconds, int checkpointIndex, string? summaryText = null, string? trigger = null, int messagesKept = 0, int tokensAfter = 0, bool mergedPrevious = false)
        => _writer.WriteEventAsync("checkpoint", new
        {
            kind = "checkpoint",
            status = "done",
            title = $"Checkpoint #{checkpointIndex} — {messagesCompressed} messages → summary",
            trigger = trigger,
            messages_compressed = messagesCompressed,
            messages_kept = messagesKept,
            duration_seconds = durationSeconds,
            checkpoint_index = checkpointIndex,
            summary_text = summaryText,
            tokens_after = tokensAfter,
            merged_previous = mergedPrevious,
        });

    public Task OnUsageAsync(int inputTokens, int outputTokens, int totalTokens, int contextTokens, int contextWindow, double genTps, double avgTps)
    {
        var (checkpointAt, compactAt) = ContextBudget.Thresholds(
            contextWindow, _loopFactory.Config, _acpSession.State.Meta.ToolDefTokens);
        return _writer.WriteEventAsync("usage", new
        {
            input_tokens = inputTokens,
            output_tokens = outputTokens,
            total_tokens = totalTokens,
            context_tokens = contextTokens,
            context_window = contextWindow,
            context_source = _acpSession.State.EffectiveContext is { } eff
                ? OpenMono.Utils.ContextResolver.SourceName(eff.Source)
                : null,
            checkpoint_at_tokens = checkpointAt,
            compact_at_tokens = compactAt,
            gen_tps = genTps,
            avg_tps = avgTps,
        });
    }

    public Task OnSubAgentLogAsync(string line)
        => _writer.WriteEventAsync("sub_agent_log", new { line });

    public Task OnOutputTruncatedAsync(string toolName)
        => _writer.WriteEventAsync("output_truncated", new { tool_name = toolName });

    public Task OnOutputTruncatedAsync(string toolName, string? reason, int thinkingChars)
        => _writer.WriteEventAsync("output_truncated", new { tool_name = toolName, reason, thinking_chars = thinkingChars });

    public Task OnEscalatedAsync(string kind, string scope, string? errorCode = null)
        => _writer.WriteEventAsync("escalated", new { kind, scope, error_code = errorCode });
}

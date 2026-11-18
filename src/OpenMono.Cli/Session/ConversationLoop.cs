using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.History;
using OpenMono.Hooks;
using OpenMono.Llm;
using OpenMono.Memory;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Tools;
using OpenMono.Utils;

namespace OpenMono.Session;

public sealed class ConversationLoop : IDisposable
{
    private readonly ILlmClient _llm;
    private readonly ToolRegistry _tools;
    private readonly PermissionEngine _permissions;
    private readonly IOutputSink _output;
    private readonly IInputReader _input;
    private readonly ILiveFeedback? _liveFeedback;
    private readonly AppConfig _config;
    private readonly SessionState _session;
    private readonly Compactor _compactor;
    private readonly Checkpointer _checkpointer;
    private readonly MemoryStore? _memoryStore;
    private readonly HookRunner _hookRunner;
    private readonly TurnJournal _journal;
    private readonly CursorStore _cursorStore;
    private readonly ToolResultCache _cache;
    private readonly ArtifactStore _artifactStore;
    private readonly IAcpEventSink? _sink;
    private readonly IAcpUserInteraction? _interaction;
    private readonly IToolExecutor _executor;
    private readonly IReadOnlyList<ITool>? _toolSubset;
    private readonly Func<string?>? _dequeuePendingUserInput;
    private readonly Action<string>? _onPendingUserInputInjected;
    // Pops a mode toggle the user parked mid-turn (Plan↔Build). Applied at the
    // tool-call seam (top of each iteration) instead of at end-of-turn, so the
    // model runs the REST of this turn under the new mode instead of finishing
    // the old one. Null on the TUI path (its /mode command flips directly).
    private readonly Func<string?>? _popPendingModeAction;

    private readonly DoomLoopDetector _doomLoop = new();
    private readonly IdenticalOutputGuard _identicalOutput;

    /// <summary>Tiered escalation state for the doom loop (nudge → strong nudge → escalate).</summary>
    private readonly DoomLoopState _doomLoopState = new();

    /// <summary>Explore/read budget + post-success wrap-up guard (nudge → finish per turn).</summary>
    private readonly ExploreBudgetTracker _exploreBudget;

    private readonly int _maxIterations;
    private readonly int _agentDepth;

    /// <summary>
    /// The model name for this session: the session's explicit model (set by <c>/model</c> or
    /// <c>/models</c> when a backend is chosen) if present, else the process-wide config model.
    /// This is what is sent to the LLM and what token estimates / reasoning profiles key off, so
    /// a per-session backend/model switch takes effect immediately.
    /// </summary>
    private string ActiveModel =>
        string.IsNullOrWhiteSpace(_session.Model) ? _config.Llm.Model : _session.Model;

    /// <summary>
    /// Per-session context window: the value adopted when this session switched to a
    /// backend whose server advertises a different n_ctx (session metadata), else the
    /// process-wide config value. Per-session so one ACP session's backend switch
    /// cannot warp another session's compaction threshold or context gauge.
    /// </summary>
    private int ContextSize => _session.Meta.ContextWindow ?? _config.Llm.ContextSize;

    public ConversationLoop(
        ILlmClient llm,
        ToolRegistry tools,
        PermissionEngine permissions,
        IOutputSink output,
        IInputReader input,
        ILiveFeedback? liveFeedback,
        AppConfig config,
        SessionState session,
        Compactor? compactor = null,
        MemoryStore? memoryStore = null,
        HookRunner? hookRunner = null,
        TurnJournal? journal = null,
        ToolResultCache? cache = null,
        ArtifactStore? artifactStore = null,
        Checkpointer? checkpointer = null,
        IAcpEventSink? sink = null,
        IToolExecutor? executor = null,
        IReadOnlyList<ITool>? toolSubset = null,
        IAcpUserInteraction? interaction = null,
        int maxIterations = 1000,
        int agentDepth = 0,
        Func<string?>? dequeuePendingUserInput = null,
        Action<string>? onPendingUserInputInjected = null,
        Func<string?>? popPendingModeAction = null,
        PermissionStore? store = null)
    {
        _llm = llm;
        _tools = tools;
        _output = output;
        if (interaction is null)
        {
            _input = input;
            _permissions = permissions;
        }
        else
        {






            // ACP path: reuse the session's store so grants survive across loops.
            // A fresh store keeps standalone (non-ACP) construction working.
            var adapter = new AcpInputReaderAdapter(interaction);
            _input = adapter;
            _permissions = new PermissionEngine(config, output, adapter, store: store);
        }
        _exploreBudget = new ExploreBudgetTracker(config);
        _liveFeedback = liveFeedback;
        _config = config;
        _identicalOutput = new IdenticalOutputGuard(
            config.IdenticalOutput.WarnAfterOrDefault,
            config.IdenticalOutput.BlockAfterOrDefault);
        _session = session;
        _compactor = compactor ?? new Compactor(llm, ContextSize);
        _checkpointer = checkpointer ?? new Checkpointer(llm, ContextSize);
        _memoryStore = memoryStore;
        _hookRunner = hookRunner ?? new HookRunner(config, msg => _output.WriteWarning(msg));
        _journal = journal ?? TurnJournal.ForSession(session, config);
        _cursorStore = new CursorStore();
        _cache = cache ?? new ToolResultCache();
        _artifactStore = artifactStore ?? ArtifactStore.ForSession(session, config.DataDirectory);
        _sink = sink;
        _interaction = interaction;



        _executor = executor ?? new LocalToolExecutor(
            _journal,
            _output,
            _config,
            _session,
            _permissions,
            _cache,
            _artifactStore,
            _hookRunner,
            _sink);
        _toolSubset = toolSubset;
        _maxIterations = maxIterations;
        _agentDepth = agentDepth;
        _dequeuePendingUserInput = dequeuePendingUserInput;
        _onPendingUserInputInjected = onPendingUserInputInjected;
        _popPendingModeAction = popPendingModeAction;
    }

    public void Dispose()
    {
        _journal.Dispose();
        _cache.Dispose();
        _artifactStore.Dispose();
    }

    public async Task RunTurnAsync(string userInput, IReadOnlyList<ContentPart>? imageParts, CancellationToken ct)
    {
        _doomLoop.Reset();
        _doomLoopState.Reset();
        _identicalOutput.Reset();
        _exploreBudget.Reset();
        // A fresh user message acknowledges any pending escalation barrier.
        _session.Meta.AwaitingEscalationAck = false;
        _session.AddMessage(new Message {
            Role = MessageRole.User,
            Content = imageParts is { Count: > 0 }
                ? $"[{imageParts.Count} image(s)] {userInput}"
                : userInput,
            ContentParts = imageParts is { Count: > 0 }
                ? [new TextPart(userInput), .. imageParts]
                : null
        });
        if (imageParts is { Count: > 0 } && !_config.VisionEnabled)
        {
            _output.WriteWarning("Image attached but vision is not enabled — enable it with: openmono config set inference.vision_enabled true (the inference server must serve a vision-capable model). Re-run 'openmono setup' on the inference box to install the projector.");
            return;
        }
        _session.TurnCount++;
        await RunTurnInternalAsync(ct);
    }






    public Task ContinueTurnAsync(CancellationToken ct) => RunTurnInternalAsync(ct);

    /// <summary>
    /// Resume after a permission pause by actually executing (or, if denied, refusing)
    /// the tool calls from the last assistant message that have not yet been answered,
    /// appending the REAL <see cref="ToolResult"/> for each.
    ///
    /// This replaces the old "Permission granted — re-issue the tool call" handshake.
    /// That handshake never executed the tool: the file was never written, and the model
    /// routinely read "permission granted" as "done" and hallucinated success. Here the
    /// approved tool runs server-side and the model sees ground truth (real output or a
    /// real error). The caller must seed the permission decision (so this execution does
    /// not re-prompt) before invoking this.
    /// </summary>
    public async Task ResolvePendingToolCallsAsync(bool granted, CancellationToken ct)
    {
        var lastAssistant = _session.Messages
            .LastOrDefault(m => m.Role == MessageRole.Assistant && m.ToolCalls is { Count: > 0 });
        if (lastAssistant?.ToolCalls is null)
        {
            Log.Warn("[Resume] No pending tool calls to resolve after permission decision.");
            return;
        }

        var answered = _session.Messages
            .Where(m => m.Role == MessageRole.Tool && m.ToolCallId is not null)
            .Select(m => m.ToolCallId!)
            .ToHashSet();

        var context = BuildToolContext();

        foreach (var call in lastAssistant.ToolCalls)
        {
            if (answered.Contains(call.Id)) continue;

            ToolResult result;
            if (!granted)
            {
                var ctxSummary = LocalToolExecutor.SummarizeToolArgs(call.Arguments);
                result = ToolResult.Error(
                    $"The user DENIED permission for {call.Name}" +
                    (string.IsNullOrEmpty(ctxSummary) ? "" : $" ({ctxSummary})") + ". " +
                    "Do not retry this operation. Briefly tell the user you could not complete it, " +
                    "then ask how they would like to proceed.");
            }
            else
            {
                // Permission was granted; the caller seeded the decision so this does
                // not re-prompt. Execute for real and capture the actual result.
                var tool = _tools.Resolve(call.Name);
                result = await ExecuteGuardedAsync(call, tool, context, ct);
            }

            // Non-local executors can produce unbounded output; persist it as an
            // artifact so history keeps the ArtifactStore head+tail preview
            // instead of a head-only cut that loses the tail (where errors live).
            if (result.ModelPreview.Length > _artifactStore.LargeOutputThreshold)
                result = _artifactStore.PersistAndReplace(result, call.Name);

            var content = result.ContentForModel;

            _session.AddMessage(new Message
            {
                Role = MessageRole.Tool,
                ToolCallId = call.Id,
                ToolName = call.Name,
                Content = content,
                IsError = result.IsError,
            });

            if (_sink is not null)
            {
                if (!granted)
                {
                    // Denied: the tool never executed and ExecuteAsync (which normally emits
                    // status/end) was skipped, so emit them here or the card stays stuck on the
                    // ⏸ awaiting-permission icon. Show a short user-facing note — NOT the
                    // model-directed "do not retry / tell the user…" text that lives in ModelPreview.
                    await _sink.OnToolResultPreviewAsync(call.Id, "Permission denied by user.", null);
                    await _sink.OnToolStatusAsync(call.Id, "failed");
                    await _sink.OnToolEndAsync(call.Id, call.Name, ok: false, durationMs: 0.0);
                }
                else
                {
                    var artifactId = result.Artifacts.Count > 0 ? result.Artifacts[0].Id : null;
                    await _sink.OnToolResultPreviewAsync(call.Id, result.ModelPreview, artifactId);
                }
            }
        }
    }

    /// <summary>
    /// Deterministic playbook execution for the <c>/playbook</c> slash command.
    /// Bypasses the LLM: constructs a <c>Playbook</c> tool call directly, executes
    /// it via the normal executor (so permission pauses, sink events, and
    /// cancellation all behave identically), appends the Assistant + Tool messages
    /// for history, and — on abort — appends the escalation barrier so a later
    /// LLM turn cannot silently re-run the playbook's work by hand.
    /// Returns the raw <see cref="Tools.ToolResult"/> for the caller to report.
    /// </summary>
    public async Task<Tools.ToolResult> ExecutePlaybookDirectAsync(
        string name, string arguments, bool resume, CancellationToken ct)
    {
        // Explicit invocation is new direction (REPL twin of the ACP /playbook command).
        _session.Meta.AwaitingEscalationAck = false;
        var callId = $"pb_{Guid.NewGuid():N}"[..20];
        var argsJson = JsonSerializer.Serialize(new { name, arguments, resume });
        var call = new ToolCall { Id = callId, Name = "Playbook", Arguments = argsJson };
        var tool = _tools.Resolve("Playbook");
        var context = BuildToolContext();

        Tools.ToolResult result;
        try
        {
            result = await ExecuteGuardedAsync(call, tool, context, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        _session.AddMessage(new Message
        {
            Role = MessageRole.Assistant,
            Content = $"[Direct invocation] /playbook {name}",
            ToolCalls = [call],
        });
        _session.AddMessage(new Message
        {
            Role = MessageRole.Tool,
            ToolCallId = call.Id,
            ToolName = call.Name,
            Content = result.ContentForModel,
            IsError = result.IsError,
        });

        if (result.BreakTurn || result.EscalatedToUser)
            await AppendPlaybookEscalationBarrierAsync(name, result, ct);

        return result;
    }

    /// <summary>
    /// Appends a User-role stop barrier after a playbook abort/escalation, marks the
    /// session as awaiting user acknowledgement, and notifies the sink. A bare Tool
    /// failure message is not enough: the next LLM turn reads it as a normal failed
    /// tool result and retries the instructions manually outside the playbook.
    /// </summary>
    public async Task AppendPlaybookEscalationBarrierAsync(
        string playbookName, Tools.ToolResult result, CancellationToken ct)
    {
        var barrier =
            $"[System: Playbook '{playbookName}' was aborted ({(result.ErrorCode ?? "aborted")}). " +
            "Stop: do NOT re-run it, do NOT resume it, and do NOT re-implement its steps manually " +
            "with other tools. Briefly report what was already completed and wait for the user's direction.]";
        _session.AddMessage(new Message { Role = MessageRole.User, Content = barrier });
        _session.Meta.AwaitingEscalationAck = true;
        _journal.FinishTurn($"playbook_aborted:{result.ErrorCode ?? "aborted"}");
        if (_sink is not null)
        {
            await _sink.OnSubAgentLogAsync($"Playbook '{playbookName}' aborted — escalation barrier appended.");
            await _sink.OnEscalatedAsync("playbook_aborted", playbookName, result.ErrorCode);
        }
    }

    private async Task RunTurnInternalAsync(CancellationToken ct)
    {
        _doomLoop.Reset();
        _exploreBudget.Reset();
        _liveFeedback?.BeginTurn();
        // TokenTracker is the single source of truth for cumulative token totals; mirror them
        // into the session-level counter so persistence, /status and exporters stay in sync.
        _session.Meta.TokenTracker?.OnTotalsChanged = totals => _session.TotalTokensUsed = totals;

        try
        {

        var parentMsgId = _session.Messages.Count > 1
            ? _session.Messages[^2].ToolCallId ?? $"msg_{_session.Messages.Count - 2}"
            : null;
        _journal.StartTurn(_session.TurnCount, parentMsgId, ActiveModel);
        _turnUsageReported = false;

        _output.WriteDebug($"[Turn] #{_session.TurnCount} — {_session.Messages.Count} messages, ~{_session.TotalTokensUsed} tokens used");

        var preForwardEstimate = TokenEstimate.EstimatePayload(_checkpointer.BuildContextWindow(_session), _tools.BuildToolDefinitionsFor(_tools.All.Select(t => t.Name)), ActiveModel);
        _output.WriteDebug($"[OMA_TRIGGER] pre-turn forward={preForwardEstimate} contextSize={ContextSize}");

        if (_checkpointer.NeedsCheckpoint(_session, preForwardEstimate))
        {
            _output.WriteDebug($"[Checkpoint] Triggered pre-turn — messages={_session.Messages.Count} forward={preForwardEstimate}");
            _session.Meta.IsCheckpointing = true;
            _output.ShowWaitingIndicator("Checkpointing");
            if (_sink is not null)
                await _sink.OnCheckpointStartedAsync("pre-turn", preForwardEstimate);
            var cpSw = Stopwatch.StartNew();
            try
            {
                var entry = await _checkpointer.CreateCheckpointAsync(_session, ct);
                cpSw.Stop();
                await RenderCheckpoint(entry, cpSw.Elapsed, "pre-turn");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                cpSw.Stop();
                _output.WriteDebug($"[Checkpoint] Failed pre-turn — {ex.GetType().Name}");
                if (_sink is not null)
                    await _sink.OnSubAgentLogAsync($"Checkpoint failed: {ex.Message}");
                throw;
            }
            finally
            {
                _session.Meta.IsCheckpointing = false;
                _output.ClearWaitingIndicator();
            }
            _output.WriteDebug($"[Checkpoint] Done — effective window={_checkpointer.BuildContextWindow(_session).Count} messages");
        }

        else if (_compactor.NeedsCompaction(_checkpointer.BuildContextWindow(_session), preForwardEstimate))
        {
            await RunCompactionAsync(preForwardEstimate, customInstructions: null, ct, reason: "auto");
            if (TryAbortIfStillOverflows())
                return;
        }

        var thinking = _session.Meta.ThinkingEnabled;
        var thinkingLevel = _session.Meta.ThinkingLevel ?? "off";
        var profile = Utils.ModelReasoningProfile.Resolve(ActiveModel, _config.Llm.ServerReasoning);
        var requestEffort = Utils.ModelReasoningProfile.SelectRequestEffort(
            _config.Llm.ReasoningEffort, thinkingLevel, thinking, profile.Kind);
        // llm.reasoning_effort is sent even when the session thinking flag is off,
        // so the 3060 profile can force "low" without the effort proxy. Sampler
        // overrides stay tied to the session flag.
        var enableThinking = thinking || Utils.ModelReasoningProfile.IsActiveEffort(requestEffort);

        var options = new LlmOptions
        {
            Model = ActiveModel,
            MaxTokens = _config.Llm.MaxOutputTokens,
            TopP = thinking && profile.ThinkingTopP is { } ttp ? ttp : _config.Llm.TopP,
            TopK = _config.Llm.TopK,
            MinP = _config.Llm.MinP,
            RepetitionPenalty = _config.Llm.RepetitionPenalty,

            Temperature = thinking && profile.ThinkingTemperature is { } tt ? tt : _config.Llm.Temperature,
            PresencePenalty = thinking ? 0.0 : _config.Llm.PresencePenalty,
            EnableThinking = enableThinking,
            ReasoningEffort = requestEffort,
            PreserveThinking = profile.PreserveThinking && thinking,
        };

        var maxIterations = _maxIterations;
        var overflowRecoveredThisTurn = false;
        // Thinking-only stall recovery (see the outputTruncated branch below): how many
        // recovery retries this turn has already spent, and the downgraded options used
        // for the single retry round that follows a stall.
        var stallRecoveries = 0;
        var stallRecoveryCap = _config.Llm.StallRecoveryRetries;
        LlmOptions? degradedOptions = null;
        var streamResetRecoveredThisTurn = false;
        // Truncation retries are bounded per turn: a model stuck on a payload
        // larger than max_tokens must not burn the whole iteration budget
        // re-emitting the same discarded call forever.
        const int MaxTruncationRetries = 3;
        var truncationRetries = 0;

        for (var i = 0; i < maxIterations; i++)
        {
            ct.ThrowIfCancellationRequested();

            if (i > 0)
            {
                if (_dequeuePendingUserInput is not null)
                {
                    while (_dequeuePendingUserInput() is { } pendingInput)
                    {
                        _session.AddMessage(new Message { Role = MessageRole.User, Content = pendingInput });
                        _onPendingUserInputInjected?.Invoke(pendingInput);
                    }
                }

                // Tool-call seam: a Plan↔Build toggle the user parked mid-turn is
                // applied HERE — after the previous iteration's tools landed, before
                // the next LLM call. The tool set (below) and the ephemeral mode
                // banner are recomputed from _session.Meta.PlanMode every iteration,
                // so the model sees the new mode for the rest of this turn. The
                // frontend learns about it via OnModeChangedAsync (same live push an
                // agent-initiated flip uses) instead of waiting for end-of-turn.
                if (_popPendingModeAction is not null)
                {
                    var pendingMode = _popPendingModeAction();
                    if (!string.IsNullOrEmpty(pendingMode))
                    {
                        var wantPlan = pendingMode.Equals("plan", StringComparison.OrdinalIgnoreCase);
                        if (_session.Meta.PlanMode != wantPlan)
                        {
                            if (_sink is not null)
                                await _sink.OnModeChangedAsync(wantPlan ? "plan" : "build");
                            else
                                _session.Meta.PlanMode = wantPlan;
                            _session.AddMessage(new Message
                            {
                                Role = MessageRole.User,
                                Content = wantPlan ? ModeInstructions.SwitchedToPlan : ModeInstructions.SwitchedToBuild,
                            });
                            _output.WriteInfo(wantPlan
                                ? "✓ Switched to Plan mode — only read-only tools are available"
                                : "✓ Switched to Build mode — all tools are available");
                            Log.Info($"[OMA_MODE] Iteration {i}: applied parked mode toggle '{pendingMode}' at tool seam → {(_session.Meta.PlanMode ? "plan" : "build")}");
                        }
                    }
                }

                var iterForwardEstimate = TokenEstimate.EstimatePayload(_checkpointer.BuildContextWindow(_session), _tools.BuildToolDefinitionsFor(_tools.All.Select(t => t.Name)), ActiveModel);
                _output.WriteDebug($"[OMA_TRIGGER] mid-turn forward={iterForwardEstimate} contextSize={ContextSize}");
                if (_checkpointer.NeedsCheckpoint(_session, iterForwardEstimate))
                {
                    _output.WriteDebug($"[Checkpoint] Triggered mid-turn — messages={_session.Messages.Count} forward={iterForwardEstimate}");
                    _session.Meta.IsCheckpointing = true;
                    _output.ShowWaitingIndicator("Checkpointing");
                    if (_sink is not null)
                        await _sink.OnCheckpointStartedAsync("mid-turn", iterForwardEstimate);
                    var cpSw = Stopwatch.StartNew();
                    try
                    {
                        var entry = await _checkpointer.CreateCheckpointAsync(_session, ct);
                        cpSw.Stop();
                        await RenderCheckpoint(entry, cpSw.Elapsed, "mid-turn");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        cpSw.Stop();
                        _output.WriteDebug($"[Checkpoint] Failed mid-turn — {ex.GetType().Name}");
                        if (_sink is not null)
                            await _sink.OnSubAgentLogAsync($"Checkpoint failed: {ex.Message}");
                        throw;
                    }
                    finally
                    {
                        _session.Meta.IsCheckpointing = false;
                        _output.ClearWaitingIndicator();
                    }
                    _output.WriteDebug($"[Checkpoint] Done — effective window={_checkpointer.BuildContextWindow(_session).Count} messages");
                    _doomLoop.Reset();
                    i = -1; continue;
                }
                else if (_compactor.NeedsCompaction(_checkpointer.BuildContextWindow(_session), iterForwardEstimate))
                {
                    await RunCompactionAsync(iterForwardEstimate, customInstructions: null, ct, reason: "auto");
                    _doomLoop.Reset();
                    i = -1; continue;
                }
            }

            if (i > 0)
                _output.WriteDebug($"[Turn] Iteration {i + 1}/{maxIterations}");

            var contextWindow = _checkpointer.BuildContextWindow(_session);

            // Recompute the tool set EACH iteration so a mid-turn mode flip (e.g. ImplementPlan
            // switching Plan→Build) immediately changes which tools the model is offered — the
            // banner below and these defs always reflect the same, current mode.
            // HostExec is only offered while the session is paired with a host daemon
            // (HostEnabled); when Host is off the tool is not in the model's tool set at all,
            // so it cannot be called (enforced again by a hard gate in LocalToolExecutor).
            var allowedToolNames = (_toolSubset?.Select(t => t.Name) ?? _tools.All.Select(t => t.Name))
                .Where(n => _session.Meta.HostEnabled || !string.Equals(n, "HostExec", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            // Plan mode = read-only tools, PLUS HostExec when paired: planning requires
            // inspecting host state (the container cannot see host paths), but the
            // executor gate (PlanModePolicy.HostCommandAllowedInPlanMode) only lets
            // read-only inspection commands through while planning.
            var planModeToolNames = allowedToolNames
                .Where(n => _tools.Resolve(n)?.IsReadOnly == true ||
                            (_session.Meta.HostEnabled && string.Equals(n, "HostExec", StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            var toolDefs = _session.Meta.PlanMode
                ? _tools.BuildToolDefinitionsFor(planModeToolNames)
                : _tools.BuildToolDefinitionsFor(allowedToolNames);

            // PREPEND the authoritative current-mode banner to the system message every turn
            // (ephemeral, not persisted) so it is the first thing the model reads. This is the
            // SINGLE source of mode-state truth in the prompt — the static system prompt says
            // nothing about the current mode. Both Plan and Build get a banner so the model
            // never infers its mode or parrots a stale "I'm in plan mode" from history.
            {
                var sysIdx = contextWindow.FindIndex(m => m.Role == MessageRole.System);
                if (sysIdx >= 0)
                {
                    var banner = ModeInstructions.CurrentModeBanner(_session.Meta.PlanMode, planModeToolNames);
                    // Authoritative host-state banner: tells the model, fresh every
                    // turn, whether Host mode is on and that host actions go through
                    // the HostExec tool (never AskUser, never faked with Bash). When
                    // Host is off it states the tool is unavailable so the model does
                    // not smuggle a HOST_EXEC envelope or beg the user to run commands.
                    // Host banner is MODE-AGNOSTIC: host mode only gates host ACCESS.
                    // Whether a host command may actually run (read-only vs state-changing)
                    // is the plan/build command-type gate's job — stated in the mode banner
                    // and enforced in the executor — and it applies on the host exactly as
                    // it does in the container. Keep these two banners independent.
                    var hostBanner = _session.Meta.HostEnabled
                        ? "[HOST MODE: ON — host actions go through the HostExec tool (a real tool call the user approves in their UI), never through AskUser and never faked with Bash.]"
                        : "[HOST MODE: OFF — you have NO HostExec tool and CANNOT run anything on the host. Do not emit HOST_EXEC envelopes, do not ask the user to run host commands for you, and do not fake host actions with Bash. Your Bash/FileRead/Grep/Glob tools see only the container workspace. If a host action is truly needed, tell the user to turn Host on.]";
                    contextWindow[sysIdx] = contextWindow[sysIdx] with
                    {
                        Content = banner + hostBanner + "\n\n" + (contextWindow[sysIdx].Content ?? ""),
                    };
                }
                Log.Info($"[OMA_MODE] turn {_session.TurnCount}: PlanMode={_session.Meta.PlanMode}; " +
                         $"tools offered={(_session.Meta.PlanMode ? planModeToolNames.Length : allowedToolNames.Length)} " +
                         $"({(_session.Meta.PlanMode ? "read-only" : "all")})");
            }

            // Log context window composition for debugging
            var systemMsgs = contextWindow.Count(m => m.Role == MessageRole.System);
            var userMsgs = contextWindow.Count(m => m.Role == MessageRole.User);
            var assistantMsgs = contextWindow.Count(m => m.Role == MessageRole.Assistant);
            var toolMsgs = contextWindow.Count(m => m.Role == MessageRole.Tool);
            Log.Info($"[OMA_CONTEXTWINDOW] Sending to LLM: system={systemMsgs} user={userMsgs} assistant={assistantMsgs} tool={toolMsgs} total={contextWindow.Count}");

            {
                var estTools = _tools.BuildToolDefinitionsFor(allowedToolNames);
                var estTokens = TokenEstimate.EstimatePayload(contextWindow, estTools, ActiveModel);
                var ctxSize = ContextSize;
                var pct = ctxSize > 0 ? (double)estTokens / ctxSize : 0;
                Log.Info($"[OMA_TOKENEST] forward={estTokens} contextSize={ctxSize} pct={pct:P0} " +
                         $"threshold80={(int)(ctxSize * 0.80)} threshold65={(int)(ctxSize * 0.65)}");
                _output.WriteDebug($"[OMA_TOKENEST] forward={estTokens} tokens (~{pct:P0} of {ctxSize} window)");
            }

            if (systemMsgs > 0)
            {
                var sysMsg = contextWindow.First(m => m.Role == MessageRole.System);
                var preview = sysMsg.Content?.Substring(0, Math.Min(100, sysMsg.Content?.Length ?? 0)) ?? "";
                Log.Info($"[OMA_CONTEXTWINDOW] System message preview: {preview}...");
            }

            var textBuffer = new StringBuilder();
            var thinkingBuffer = new StringBuilder();
            var toolCalls = new List<ToolCall>();
            var receivedFirstChunk = false;
            var thinkingStarted = false;
            var thinkingCollapsed = false;
            var thinkingChars = 0;
            var indicatorShown = false;
            var turnTokens = 0;
            var requestSw = Stopwatch.StartNew();
            var ttft = TimeSpan.Zero;
            var hasUsage = false;
            var outputTruncated = false;
            // For the thinking-only stall case below: reasoning chars produced before the
            // budget cut in, and whether any ToolCallDelta arrived before the cut (in which
            // case this is a plain mid-tool-call truncation, not a thinking-only stall).
            var thinkingDeltaChars = 0;
            var sawToolCallDelta = false;
            // Named tool calls the client reported as cut off mid-arguments (never executed,
            // never stored as executable arguments) — surfaced to the user below.
            var reportedTruncatedCalls = new List<TruncatedToolCallInfo>();
            var accumPromptTokens = 0;
            var accumCompletionTokens = 0;
            var accumPredictedTokens = 0;
            var accumPredictedMs = 0.0;
            var accumPredictedPerSecond = 0.0;

            var context = BuildToolContext();
            var inFlightTasks = new Dictionary<string, Task<ToolResult>>();
            using var siblingAbortCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var indicatorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var indicatorTask = Task.Delay(500, indicatorCts.Token).ContinueWith(t =>
            {
                if (!t.IsCanceled) { _output.ShowWaitingIndicator(); indicatorShown = true; }
            }, TaskScheduler.Default);

            var roundOptions = degradedOptions ?? options;
            degradedOptions = null;

            try
            {
            await foreach (var chunk in _llm.StreamChatAsync(contextWindow, toolDefs, roundOptions, ct))
            {
                if (!indicatorCts.IsCancellationRequested)
                {
                    indicatorCts.Cancel();
                    if (indicatorShown) _output.ClearWaitingIndicator();
                }

                if (chunk.ThinkingDelta is not null)
                {
                    _output.AppendThinking(chunk.ThinkingDelta);
                    thinkingBuffer.Append(chunk.ThinkingDelta);
                    thinkingStarted = true;
                    thinkingChars += chunk.ThinkingDelta.Length;
                    thinkingDeltaChars += chunk.ThinkingDelta.Length;
                    if (_sink is not null) await _sink.OnThinkingDeltaAsync(chunk.ThinkingDelta);
                    continue;
                }

                if (chunk.ToolCallProgress is not null)
                {
                    _output.ShowToolProgress(chunk.ToolCallProgress == "CreatePlan"
                        ? "Writing plan"
                        : $"Preparing {chunk.ToolCallProgress}");
                    continue;
                }

                // A named tool call whose arguments were cut off by the output limit. The client
                // refused to execute it (invalid JSON) instead of silently dropping it; surface
                // it here so the user sees which call was truncated and why it did not run.
                if (chunk.TruncatedToolCall is { } partialCall)
                {
                    outputTruncated = true;
                    reportedTruncatedCalls.Add(partialCall);
                    _output.WriteWarning($"⚠ Tool call {partialCall.Name} was cut off mid-arguments by the output token limit ({partialCall.ArgsLength} chars of partial arguments) — it was NOT executed.");
                    Log.Warn($"[OMA_TOOLCALL] Surfacing truncated tool call: {partialCall.Name} args_len={partialCall.ArgsLength}");
                    if (_sink is not null) await _sink.OnOutputTruncatedAsync(partialCall.Name);
                    continue;
                }

                if (!receivedFirstChunk)
                {
                    ttft = requestSw.Elapsed;
                    if (thinkingStarted && !thinkingCollapsed)
                    {
                        _output.CollapseThinking(thinkingChars);
                        thinkingCollapsed = true;
                    }
                    _output.StartAssistantResponse();
                    receivedFirstChunk = true;
                }

                if (chunk.TextDelta is not null)
                {
                    textBuffer.Append(chunk.TextDelta);
                    _output.StreamText(chunk.TextDelta);
                    if (_sink is not null) await _sink.OnTextDeltaAsync(chunk.TextDelta);
                }

                if (chunk.OutputTruncated)
                    outputTruncated = true;

                if (chunk.ToolCallDelta is not null)
                {
                    _output.ClearToolProgress();
                    sawToolCallDelta = true;
                    var call = chunk.ToolCallDelta;

                    // Defense in depth: even if a client failed to flag truncation, never store
                    // broken JSON in history — it would 400 the next request.
                    if (!MessageSanitizer.IsValidJsonObject(call.Arguments))
                    {
                        outputTruncated = true;
                        _output.WriteWarning($"⚠ Tool call {call.Name} had malformed arguments and was dropped.");
                        Log.Warn($"[OMA_TOOLCALL] Dropped tool call with invalid JSON: {call.Name}");
                        continue;
                    }

                    toolCalls.Add(call);

                    var tool = _tools.Resolve(call.Name);
                    if (tool is not null && tool.IsConcurrencySafe)
                    {
                        _output.WriteDebug($"[P2.4] Starting {call.Name} while streaming...");


                        inFlightTasks[call.Id] = Task.Run(
                            () => ExecuteGuardedAsync(call, tool, context, siblingAbortCts.Token),
                            siblingAbortCts.Token);
                    }
                }

                if (chunk.Usage is not null)
                {
                    // Some providers (e.g. Anthropic) split usage across two separate stream
                    // events — prompt tokens at the start, completion tokens at the end — each
                    // arriving with the other field defaulted to 0. Accumulate across the whole
                    // stream and record once below, so the second event can't clobber the first.
                    hasUsage = true;
                    accumPromptTokens += chunk.Usage.PromptTokens;
                    accumCompletionTokens += chunk.Usage.CompletionTokens;
                    accumPredictedTokens += chunk.Usage.PredictedTokens;
                    accumPredictedMs += chunk.Usage.PredictedMs;
                    if (chunk.Usage.PredictedPerSecond > 0) accumPredictedPerSecond = chunk.Usage.PredictedPerSecond;
                    turnTokens += chunk.Usage.TotalTokens;
                }

                if (chunk.IsComplete)
                    break;
            }
            }
            catch (ContextOverflowException overflow) when (!overflowRecoveredThisTurn)
            {
                overflowRecoveredThisTurn = true;
                Log.Warn($"[OMA_OVERFLOW] context overflow detected — compacting and retrying once: {overflow.Message}");
                _output.WriteWarning("Context overflow — compacting and retrying…");
                var preRetryEstimate = TokenEstimate.EstimatePayload(contextWindow, toolDefs, ActiveModel);
                await RunCompactionAsync(preRetryEstimate, customInstructions: null, ct, reason: "auto");
                _doomLoop.Reset();
                i = -1;
                continue;
            }
            catch (LlmStreamResetException reset) when (!streamResetRecoveredThisTurn)
            {
                // Mid-stream connection reset after partial output (see OpenAiCompatClient).
                // Partial text was never committed to history and no tool calls ran from this
                // iteration, so one clean retry from the last completed tool batch is safe.
                streamResetRecoveredThisTurn = true;
                Log.Warn($"[OMA_STREAM_RESET] generation stream reset — continuing the turn once: {reset.Message}");
                _output.WriteWarning("⚠ Generation stream reset — continuing from the last completed tool batch...");
                var resetNotice = "[System: The generation stream reset (connection dropped mid-response). The partial assistant message was discarded and no tool calls from it executed. Continue from the last completed tool batch — do NOT invent tool calls or results. Re-issue the next single intended tool call, or answer in text.]";
                _session.AddMessage(new Message { Role = MessageRole.User, Content = resetNotice });
                if (_sink is not null) _ = _sink.OnSubAgentLogAsync(resetNotice);
                _doomLoop.Reset();
                continue;
            }
            finally
            {
                if (!indicatorCts.IsCancellationRequested)
                    indicatorCts.Cancel();
                await indicatorTask;
                _output.ClearWaitingIndicator();
                _output.ClearToolProgress();
            }

            if (hasUsage)
            {
                _session.Meta.TokenTracker?.RecordUsage(accumPromptTokens, accumCompletionTokens);
                _session.Meta.TokenTracker?.RecordTimings(accumPredictedTokens, accumPredictedMs, accumPredictedPerSecond);
            }

            if (thinkingStarted && !thinkingCollapsed)
                _output.CollapseThinking(thinkingChars);

            _output.EndAssistantResponse(new TurnMetrics
            {
                PromptTokens = accumPromptTokens,
                CompletionTokens = hasUsage ? accumCompletionTokens : turnTokens,
                TimeToFirstToken = ttft,
                TotalElapsed = requestSw.Elapsed,
                GenTokensPerSecond = accumPredictedPerSecond,
                AvgGenTokensPerSecond = _session.Meta.TokenTracker?.AvgGenTokensPerSecond ?? 0,
            });

            var assistantMsg = new Message
            {
                Role = MessageRole.Assistant,
                Content = textBuffer.Length > 0 ? textBuffer.ToString() : null,
                ThinkingContent = thinkingBuffer.Length > 0 ? thinkingBuffer.ToString() : null,
                ToolCalls = toolCalls.Count > 0 ? toolCalls : null,
            };

            if (outputTruncated)
            {
                var thinkingOnlyStall = toolCalls.Count == 0 && !sawToolCallDelta && reportedTruncatedCalls.Count == 0;

                if (thinkingOnlyStall && stallRecoveries >= stallRecoveryCap)
                {
                    // Recovery budget spent. Stop the iteration loop instead of nudging again —
                    // the model kept burning the output budget on reasoning without ever
                    // emitting a tool call. End the turn with a distinct journal reason.
                    _output.WriteWarning($"⚠ Stall recovery exhausted after {stallRecoveryCap} attempt(s) — the model produced only reasoning, no tool call. Ending the turn.");
                    Log.Warn($"[OMA_STALL] Stall recovery exhausted: {stallRecoveries} recovery attempt(s) used, cap={stallRecoveryCap} (thinking_chars={thinkingChars})");
                    _journal.FinishTurn("stall_recovery_exhausted");
                    await EmitTurnUsageAsync();
                    return;
                }

                if (thinkingOnlyStall)
                {
                    // Thinking-only stall: the output budget ran out while the model was
                    // still reasoning — no tool call ever reached the parser. Surface it
                    // loudly and separately from the generic "incomplete tool calls were
                    // dropped" case below, which implies a call WAS started.
                    _output.WriteWarning($"⚠ Response hit the output token limit — no parsed tool call was produced (thinking-only stall, {thinkingChars} reasoning chars). Retrying with a smaller response.");
                    Log.Warn($"[OMA_STALL] Thinking-only truncation: output token budget exhausted with no parsed tool call (thinking_chars={thinkingChars})");
                    if (_sink is not null) await _sink.OnOutputTruncatedAsync("unknown", "thinking_only", thinkingChars);

                    stallRecoveries++;

                    // Recovery for a thinking-only stall: a targeted nudge (stop reasoning,
                    // emit the tool call) plus a one-round downgrade of the reasoning budget —
                    // thinking off / effort none where the provider path supports it, and a
                    // smaller output ceiling so the model cannot burn the whole budget again.
                    degradedOptions = roundOptions with
                    {
                        EnableThinking = false,
                        ReasoningEffort = "none",
                        PreserveThinking = false,
                        MaxTokens = Math.Max(1024, roundOptions.MaxTokens / 2),
                    };
                    Log.Warn($"[OMA_STALL] Stall recovery {stallRecoveries}/{stallRecoveryCap}: thinking off, effort=none, max_tokens={degradedOptions.MaxTokens}");

                    var stallAssistantContent = assistantMsg.Content ?? "[Response was truncated by the output token limit before any text could be produced.]";
                    _session.AddMessage(new Message
                    {
                        Role = MessageRole.User,
                        Content = "[System: Your previous response hit the output token limit while you were still reasoning — it produced no tool call at all. Stop reasoning and emit the tool call now: keep any thinking extremely short and output the tool call immediately.]",
                    });
                    _session.AddMessage(new Message
                    {
                        Role = MessageRole.Assistant,
                        Content = stallAssistantContent,
                        ThinkingContent = thinkingBuffer.Length > 0 ? thinkingBuffer.ToString() : null,
                    });
                    continue;
                }

                // Tell the model its output was cut off so it retries with smaller content —
                // e.g. split a large FileWrite into chunks instead of one huge call.
                var droppedNames = reportedTruncatedCalls.Count > 0
                    ? " " + string.Join(", ", reportedTruncatedCalls.Select(t => $"{t.Name} ({t.ArgsLength} chars)")) + " did not run at all."
                    : "";
                _output.WriteWarning($"⚠ Response hit the output token limit — incomplete tool calls were dropped.{droppedNames} Retrying with smaller content.");
                Log.Warn($"[OMA_LLM] Output truncated: {toolCalls.Count} tool call(s) survived, {reportedTruncatedCalls.Count} reported as truncated");
                if (_sink is not null) await _sink.OnOutputTruncatedAsync(reportedTruncatedCalls.Count > 0
                    ? reportedTruncatedCalls[^1].Name
                    : toolCalls.Count == 0 ? "unknown" : toolCalls[^1].Name);

                var assistantContent = assistantMsg.Content ?? "";
                if (string.IsNullOrEmpty(assistantContent))
                    assistantContent = "[Response was truncated by the output token limit before any text could be produced.]";
                _session.AddMessage(new Message
                {
                    Role = MessageRole.User,
                    Content = "[System: Your previous response was cut off by the output token limit. The incomplete tool call(s) were discarded — do NOT repeat them as-is. Retry with smaller content, e.g. split large file writes/edits into multiple smaller calls.]",
                });
                _session.AddMessage(new Message
                {
                    Role = MessageRole.Assistant,
                    Content = assistantContent,
                    ThinkingContent = thinkingBuffer.Length > 0 ? thinkingBuffer.ToString() : null,
                    ToolCalls = toolCalls.Count > 0 ? toolCalls : null,
                });

                if (toolCalls.Count == 0)
                {
                    truncationRetries++;
                    if (truncationRetries > MaxTruncationRetries)
                    {
                        // Endless truncation — the model cannot fit a smaller
                        // answer. Stop retrying and say so instead of looping.
                        _output.WriteWarning(
                            $"⚠ Output kept exceeding the token limit after {MaxTruncationRetries} retries — stopping the turn. " +
                            "Try narrowing the request or a model with a larger output limit.");
                        if (_sink is not null)
                            await _sink.OnSubAgentLogAsync("Truncation retries exhausted — turn stopped.");
                        _journal.FinishTurn("truncation_retry_cap");
                        break;
                    }
                    // Nothing survived — continue the iteration loop (bounded by maxIterations)
                    // so it re-enters with the truncation notice in context and the model retries
                    // with smaller content instead of the turn silently ending.
                    continue;
                }
            }
            else if (assistantMsg.Content is not null || assistantMsg.ToolCalls is { Count: > 0 })
            {
                _session.AddMessage(assistantMsg);
            }
            else
            {
                // Never store an assistant message with neither text nor tool
                // calls: providers reject it with a 400 on the NEXT request
                // ("must contain either content or tool_calls"), which surfaces
                // as a mysterious turn error one turn later. The per-request
                // sanitizer drops any already stored, so old sessions heal too.
                Log.Warn("[OMA_LLM] Skipping empty assistant message (no text, no tool calls) — " +
                    $"not storing it (thinking chars held: {thinkingBuffer.Length}).");
            }

            if (toolCalls.Count == 0)
            {
                _journal.FinishTurn("text_only");
                await EmitTurnUsageAsync();
                return;
            }

            if (_doomLoop.Check(toolCalls))
            {
                var tier = _doomLoopState.RecordHit();
                var names = string.Join(", ", toolCalls.Select(tc => tc.Name).Distinct());
                var pattern = DescribeDoomPattern(toolCalls);
                Log.Warn($"[DOOMLOOP] hit={tier} hits={_doomLoopState.ConsecutiveHits}/5 period={_doomLoop.LastPeriod} history={_doomLoop.HistoryCount} tools=[{names}] turn={_session.TurnCount}");

                if (tier == DoomLoopTier.Escalate)
                {
                    // Tier 3: the agent is stuck. End the turn with a distinct journal reason so
                    // the SHS harness can detect it (and re-run the step / surface to the user)
                    // instead of the turn silently burning its iteration budget.
                    await siblingAbortCts.CancelAsync();
                    var escMsg = $"⚠ Doom loop detected (hit {_doomLoopState.ConsecutiveHits}/5): {names} repeating. Escalating to the user. Pattern: {pattern}";
                    _output.WriteWarning(escMsg);
                    if (_sink is not null) _ = _sink.OnSubAgentLogAsync(escMsg);
                    _session.AddMessage(new Message
                    {
                        Role = MessageRole.User,
                        Content = DoomLoopPrompts.MaxWithPattern(names, pattern, _doomLoopState.ConsecutiveHits),
                    });
                    _journal.FinishTurn("doom_loop_escalated");
                    await EmitTurnUsageAsync();
                    return;
                }

                // Tier 1 / Tier 2: nudge the model to change course, then let the tool calls run.
                var nudgeLabel = DoomLoopPrompts.NudgeLabel(tier);
                var nudgeMsg = $"⚠ Doom loop detected (hit {_doomLoopState.ConsecutiveHits}/5) — {names} repeating; {nudgeLabel} the agent. Pattern: {pattern}";
                _output.WriteWarning(nudgeMsg);
                if (_sink is not null) _ = _sink.OnSubAgentLogAsync(nudgeMsg);
                _session.AddMessage(new Message { Role = MessageRole.User, Content = DoomLoopPrompts.NudgeWithPattern(names, tier, pattern, _doomLoopState.ConsecutiveHits) });
            }
            else if (_doomLoopState.RecordClean())
            {
                Log.Info($"[DOOMLOOP] streak cleared after {DoomLoopState.CleanBatchesToClear} clean batches (turn {_session.TurnCount})");
            }

            // Capture mode before tools run so an agent-initiated change (EnterPlanMode /
            // ExitPlanMode flips _session.Meta.PlanMode) can be detected and pushed to the
            // frontend below — the agent must never change mode without the UI/TUI learning.
            var planModeBeforeTools = _session.Meta.PlanMode;
            Log.Info($"[OMA_MODE_DETECT] Before tools: PlanMode={planModeBeforeTools}");

            // Keep an animated "Working" indicator on screen while tools run. Each
            // tool prints only a static start line, so a long build / install / clone
            // would otherwise look frozen until the next model round re-shows a
            // spinner. This closes that dead gap so the user always sees activity.
            _output.ShowWaitingIndicator("Working");
            List<ToolResult> results;
            try
            {
                results = await ExecuteToolCallsWithInflightAsync(toolCalls, inFlightTasks, context, siblingAbortCts, ct);
            }
            finally
            {
                _output.ClearWaitingIndicator();
            }
            Log.Info($"[OMA_MODE_DETECT] ExecuteToolCallsWithInflightAsync returned normally");

            if (results.Any(r => r.ContentForModel.Contains(IdenticalOutputGuard.ReflectMessage, StringComparison.Ordinal)))
            {
                _session.AddMessage(new Message
                {
                    Role = MessageRole.User,
                    Content = IdenticalOutputGuard.ReflectMessage,
                });
            }

            foreach (var (call, rawResult) in toolCalls.Zip(results))
            {
                // Same artifact pipeline as LocalToolExecutor: results still over
                // the artifact threshold here (e.g. from a non-local executor) are
                // persisted and replaced with the head+tail ArtifactStore preview.
                var result = rawResult;
                if (result.ModelPreview.Length > _artifactStore.LargeOutputThreshold)
                    result = _artifactStore.PersistAndReplace(result, call.Name);

                var content = result.ContentForModel;

                _session.AddMessage(new Message
                {
                    Role = MessageRole.Tool,
                    ToolCallId = call.Id,
                    ToolName = call.Name,
                    Content = content,
                    IsError = result.IsError,
                });

                if (_sink is not null)
                {
                    var artifactId = result.Artifacts.Count > 0 ? result.Artifacts[0].Id : null;
                    await _sink.OnToolResultPreviewAsync(call.Id, result.ModelPreview, artifactId);
                }
            }

            // Explore/read budget + post-success wrap-up: after each executed tool batch,
            // nudge the model when it explores without acting, or when it keeps wandering
            // after a successful edit + passing targeted test — and finish the turn once
            // the allowance is exhausted.
            var budgetAction = _exploreBudget.OnBatch(toolCalls, results);
            if (budgetAction != ExploreBudgetAction.None)
            {
                var budgetMsg = budgetAction switch
                {
                    ExploreBudgetAction.Nudge => ExploreBudgetPrompts.Nudge(_exploreBudget.NudgeAfter),
                    ExploreBudgetAction.Finish => ExploreBudgetPrompts.Finish(_exploreBudget.NudgeAfter + _exploreBudget.FinishAfter),
                    ExploreBudgetAction.PostSuccessNudge => ExploreBudgetPrompts.PostSuccessNudge(),
                    ExploreBudgetAction.PostSuccessFinish => ExploreBudgetPrompts.PostSuccessFinish(),
                    _ => "",
                };
                _output.WriteWarning(budgetMsg);
                if (_sink is not null) _ = _sink.OnSubAgentLogAsync(budgetMsg);

                if (budgetAction is ExploreBudgetAction.Finish or ExploreBudgetAction.PostSuccessFinish)
                {
                    await siblingAbortCts.CancelAsync();
                    _session.AddMessage(new Message { Role = MessageRole.User, Content = budgetMsg });
                    _journal.FinishTurn(budgetAction == ExploreBudgetAction.Finish
                        ? "explore_without_act" : "post_success_wander");
                    await EmitTurnUsageAsync();
                    return;
                }

                _session.AddMessage(new Message { Role = MessageRole.User, Content = budgetMsg });
            }

            // Agent-initiated mode change (EnterPlanMode / ExitPlanMode): keep both frontends
            // in sync. Push an SSE event to the extension UI and print to the TUI. Done here
            // (before the BreakTurn early-return) so ExitPlanMode's plan→build flip is covered.
            Log.Info($"[OMA_MODE_DETECT] After tools: PlanMode={_session.Meta.PlanMode}, Before={planModeBeforeTools}, _sink={(_sink != null ? "present" : "null")}");
            if (_session.Meta.PlanMode != planModeBeforeTools)
            {
                var modeStr = _session.Meta.PlanMode ? "plan" : "build";
                _output.WriteInfo(_session.Meta.PlanMode
                    ? "✓ Switched to Plan mode — only read-only tools are available"
                    : "✓ Switched to Build mode — all tools are available");
                Log.Info($"[OMA_MODE_DETECT] Mode changed! Calling OnModeChangedAsync('{modeStr}')");
                if (_sink is not null) await _sink.OnModeChangedAsync(modeStr);
                Log.Info($"[OMA_MODE] Agent changed mode mid-turn → {modeStr.ToUpperInvariant()}; notified frontend");
            }

            var pendingImages = results
                .Where(r => r.Images is { Count: > 0 })
                .SelectMany(r => r.Images!)
                .ToList();
            if (pendingImages.Count > 0)
                _session.AddMessage(new Message
                {
                    Role = MessageRole.User,
                    Content = $"[{pendingImages.Count} image(s) from tool calls]",
                    ContentParts = [new TextPart("Images retrieved by tools:"), .. pendingImages],
                });

            if (results.Any(r => r.BreakTurn || r.EscalatedToUser))
            {
                // Turn ends here on both paths. The plan presentation (card + PlanPresented
                // instructions) belongs ONLY to the plan path: an escalation or a non-plan
                // BreakTurn (e.g. a playbook hard abort) has no plan to present, and the
                // PlanPresented message would inject false plan-mode instructions.
                var escalatedOnly = results.Any(r => r.EscalatedToUser) && !results.Any(r => r.BreakTurn);
                if (!escalatedOnly && _session.Meta.LastPlanContent is { Length: > 0 } planText)
                {
                    if (_sink is not null)
                    {
                        // Extension: render the plan + options as a card with buttons.
                        await _sink.OnPlanReadyAsync(planText, _session.Meta.LastPlanPath, _session.Meta.LastPlanId ?? "");
                    }
                    else
                    {
                        // TUI: show the plan + options; the user types 1/2/3 to choose.
                        _output.WriteInfo("📋 Plan ready — review below:");
                        _output.WriteMarkdown(planText);
                        _output.WriteInfo($"\n{ModeInstructions.ProceedOptions}\n\n(press 1, 2, or 3 — no Enter needed)");
                    }
                    _session.AddMessage(new Message
                    {
                        Role = MessageRole.User,
                        Content = ModeInstructions.PlanPresented,
                    });
                    _journal.FinishTurn("turn_break");
                }
                else
                {
                    // Escalated (or BreakTurn with no plan): end the turn so the harness
                    // picks the abort up immediately. No further model moves.
                    // Append a User-role barrier per aborting call: without it the next
                    // turn sees only a Tool failure and re-implements the aborted work
                    // manually outside the playbook.
                    foreach (var (call, result) in toolCalls.Zip(results))
                    {
                        if (!result.BreakTurn && !result.EscalatedToUser) continue;
                        await AppendPlaybookEscalationBarrierAsync(
                            DescribeAbortingCall(call), result, ct);
                    }
                    _journal.FinishTurn(escalatedOnly ? "escalated_to_user" : "turn_break");
                }
                await EmitTurnUsageAsync();
                return;
            }
        }

        await ReportIterationCapAsync(maxIterations, new List<ToolCall>(), ct);
        _journal.FinishTurn("max_iterations");
        await EmitTurnUsageAsync();
        }
        finally
        {
            // Guarantee terminal numbers for every turn — including aborts and
            // errors, which exit above without passing a turn-exit site. Uses
            // last-known tracker values; harmless no-op without a sink.
            if (!_turnUsageReported)
                await EmitUsageAsync();
            _liveFeedback?.EndTurn();
        }
    }

    private async Task ReportIterationCapAsync(int maxIterations, List<ToolCall> lastToolCalls, CancellationToken ct)
    {
        var toolCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var filesTouched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "FileRead", "FileEdit", "FileWrite", "Read", "Edit", "Write" };

        foreach (var msg in _session.Messages)
        {
            if (msg.ToolCalls is null) continue;
            foreach (var call in msg.ToolCalls)
            {
                toolCounts.TryGetValue(call.Name, out var n);
                toolCounts[call.Name] = n + 1;

                if (!fileToolNames.Contains(call.Name)) continue;
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(call.Arguments);
                    foreach (var key in new[] { "file_path", "path" })
                    {
                        if (doc.RootElement.TryGetProperty(key, out var el)
                            && el.ValueKind == System.Text.Json.JsonValueKind.String)
                        {
                            var p = el.GetString();
                            if (!string.IsNullOrWhiteSpace(p)) filesTouched.Add(p);
                        }
                    }
                }
                catch { }
            }
        }

        _output.WriteWarning($"Safety cap reached — the agent consumed all {maxIterations} steps allowed per turn.");
        _output.WriteWarning("This limit exists to prevent runaway tasks from running indefinitely.");
        _output.WriteInfo("Session breakdown:");

        if (toolCounts.Count > 0)
        {
            var toolSummary = string.Join("  ", toolCounts
                .OrderByDescending(kv => kv.Value)
                .Select(kv => $"{kv.Key}×{kv.Value}"));
            _output.WriteInfo($"  Tools used:   {toolSummary}");
        }

        if (filesTouched.Count > 0)
            _output.WriteInfo($"  Files touched ({filesTouched.Count}): {string.Join(", ", filesTouched.OrderBy(f => f))}");

        if (lastToolCalls.Count > 0)
        {
            var lastArgs = lastToolCalls[0].Arguments;
            if (lastArgs.Length > 150) lastArgs = lastArgs[..150] + "…";
            _output.WriteInfo($"  Last action:  {lastToolCalls[0].Name} — {lastArgs}");
        }

        _output.WriteInfo("Summarising what was accomplished...");

        var convText = new System.Text.StringBuilder();
        foreach (var msg in _session.Messages)
        {
            if (msg.Role == MessageRole.System) continue;
            var role = msg.Role.ToString().ToUpperInvariant();
            convText.AppendLine($"[{role}]: {msg.Content ?? "(tool call/result)"}\n");
        }

        var summaryMessages = new List<Message>
        {
            new()
            {
                Role = MessageRole.System,
                Content = """
                    An AI coding agent was stopped after hitting its iteration cap. Summarise what it accomplished.
                    Use short bullet points only. Cover:
                    - What was completed
                    - What was partially done or in progress
                    - What was not started or left unresolved
                    - Any repeated errors or blockers the agent kept hitting

                    Do not call tools. Plain text only.
                    """,
            },
            new() { Role = MessageRole.User, Content = convText.ToString() },
        };

        try
        {
            var sb = new System.Text.StringBuilder();
            var opts = new LlmOptions { MaxTokens = 1024, Temperature = 0.1 };
            await foreach (var chunk in _llm.StreamChatAsync(summaryMessages, tools: null, opts, ct))
            {
                if (chunk.TextDelta is not null) sb.Append(chunk.TextDelta);
            }
            if (sb.Length > 0)
                _output.WriteInfo(sb.ToString());
        }
        catch (Exception ex)
        {
            _output.WriteDebug($"[IterationCap] Summary call failed: {ex.Message}");
        }

        _output.WriteInfo("To continue:");
        _output.WriteInfo("  Type your next message — the agent will pick up from context");
        _output.WriteInfo("  /compact    — summarise history to free context space before continuing");
        _output.WriteInfo("  /checkpoint — compress older turns and continue with a fresh window");
        _output.WriteInfo("  /clear      — wipe the session and start fresh");
    }

    public async Task RunManualCompactionAsync(string? customInstructions, CancellationToken ct)
    {
        var lastPromptTokens = _session.Meta.TokenTracker?.LastPromptTokens ?? 0;
        await RunCompactionAsync(lastPromptTokens, customInstructions, ct, reason: "manual");
        TryAbortIfStillOverflows();
    }

    private bool TryAbortIfStillOverflows()
    {
        var estimate = TokenEstimate.EstimatePayload(
            _checkpointer.BuildContextWindow(_session),
            _tools.BuildToolDefinitionsFor(_tools.All.Select(t => t.Name)),
            ActiveModel);

        if (estimate <= ContextSize)
            return false;

        var systemMessages = _session.Messages
            .Where(m => m.Role == MessageRole.System)
            .DefaultIfEmpty(new Message { Role = MessageRole.System, Content = "" })
            .ToList();
        var baseEstimate = TokenEstimate.EstimatePayload(
            systemMessages,
            _tools.BuildToolDefinitionsFor(_tools.All.Select(t => t.Name)),
            ActiveModel);

        _output.WriteError(
            $"Context still exceeds the window after compaction: ~{estimate} of " +
            $"{ContextSize} tokens. " +
            (baseEstimate > ContextSize
                ? $"The base prompt (system + {_tools.All.Count} tool definitions) alone is ~{baseEstimate} tokens — " +
                  "larger than the configured context_size, so no conversation can fit. " +
                  "Raise context_size, or remove tool definitions to shrink the base prompt."
                : "The most recent turns are too large to summarise away. " +
                  "Trim the latest messages or raise context_size."));
        _output.WriteDebug($"[OMA_OVERFLOW] post-compaction still overflows — estimate={estimate} base={baseEstimate} contextSize={ContextSize}");
        return true;
    }

    private async Task RenderCheckpoint(CheckpointEntry entry, TimeSpan elapsed, string trigger)
    {
        var contextWindow = _checkpointer.BuildContextWindow(_session);
        var report = new CheckpointReport
        {
            CheckpointIndex = _session.Checkpoints.Count,
            MessagesCompressed = entry.MessagesCompressed,
            MessagesKept = contextWindow.Count,
            Duration = elapsed,
            Trigger = trigger,
            SummaryText = entry.Summary,
        };
        report.RenderTo(_output.WriteInfo);

        // Reflect the new (smaller) occupancy immediately, mirroring the compaction path —
        // otherwise the pre-checkpoint number stays on the context ring until the next real
        // usage event arrives (which can take a long time over a slow relay).
        var tokensAfter = TokenEstimate.EstimatePayload(contextWindow, _tools.BuildToolDefinitionsFor(_tools.All.Select(t => t.Name)), ActiveModel);
        _session.Meta.TokenTracker?.SetEstimatedPromptTokens(tokensAfter);

        if (_sink is not null)
        {
            await _sink.OnCheckpointAsync(entry.MessagesCompressed, elapsed.TotalSeconds, report.CheckpointIndex, entry.Summary, trigger, report.MessagesKept, tokensAfter);
            await EmitUsageAsync();
        }
    }

    private async Task RunCompactionAsync(int promptTokens, string? customInstructions, CancellationToken ct, string reason)
    {
        if (!Compactor.HasCompactableContent(_session.Messages))
        {
            _output.WriteDebug($"[Compact] Skipped ({reason}) — messages={_session.Messages.Count} lastPromptTokens={promptTokens}");
            if (reason == "manual")
                _output.WriteInfo("Nothing to compact — conversation too short or already compact.");
            return;
        }

        _output.WriteDebug($"[Compact] Triggered ({reason}) — messages={_session.Messages.Count} lastPromptTokens={promptTokens}");
        _session.Meta.IsCompacting = true;
        _output.ShowWaitingIndicator("Compacting");
        if (_sink is not null)
            await _sink.OnCompactionStartedAsync(reason, promptTokens);
        CompactionReport report;
        try
        {
            SessionState compacted;
            (compacted, report) = await _compactor.CompactAsync(_session, customInstructions, ct);
            report = report with { Reason = reason };

            _session.Messages.Clear();
            foreach (var msg in compacted.Messages)
                _session.AddMessage(msg);

            // Compaction re-summarises full raw history, so any prior checkpoint (which pointed
            // at an index into the now-discarded message list) is stale — drop it, or
            // BuildContextWindow would splice a checkpoint bubble that no longer lines up.
            _session.Checkpoints.Clear();
            _session.CheckpointCutoffIndex = 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _output.WriteDebug($"[Compact] Failed ({reason}) — {ex.GetType().Name}");
            if (_sink is not null)
                await _sink.OnSubAgentLogAsync($"Compaction failed ({reason}): {ex.Message}");
            throw;
        }
        finally
        {
            _session.Meta.IsCompacting = false;
            _output.ClearWaitingIndicator();
        }

        // Reflect the new (smaller) occupancy immediately, rather than leaving the pre-compaction
        // number on screen until the next real LLM response reports usage.
        _session.Meta.TokenTracker?.SetEstimatedPromptTokens(report.TokensAfter);

        report.RenderTo(_output.WriteInfo, promptTokens);
        _output.WriteDebug($"[Compact] Done — {_session.Messages.Count} messages remaining");

        if (_sink is not null)
            await _sink.OnCompactionAsync(report.MessagesCompressed, report.Duration.TotalSeconds, _session.Checkpoints.Count, report.SummaryText, reason,
                report.MessagesBefore, report.MessagesAfter, report.TokensBefore, report.TokensAfter);

        await EmitUsageAsync();
    }

    private Task EmitUsageAsync()
    {
        if (_sink is null) return Task.CompletedTask;
        var tracker = _session.Meta.TokenTracker;
        if (tracker is null) return Task.CompletedTask;
        // context_tokens = LastPromptTokens (the full conversation sent on the most recent call =
        // current context occupancy); context_window = n_ctx (server-detected at startup).
        return _sink.OnUsageAsync(
            tracker.TotalPromptTokens,
            tracker.TotalCompletionTokens,
            tracker.TotalTokens,
            tracker.LastPromptTokens,
            ContextSize,
            tracker.LastGenTokensPerSecond,
            tracker.AvgGenTokensPerSecond);
    }

    /// <summary>
    /// Turn-exit usage emission. Marks the turn as reported so the
    /// RunTurnInternalAsync finally-block can top-up exactly the turns that
    /// exit another way (abort, error) — every turn ends with terminal numbers.
    /// </summary>
    private bool _turnUsageReported;

    private Task EmitTurnUsageAsync()
    {
        _turnUsageReported = true;
        return EmitUsageAsync();
    }


    private async Task<List<ToolResult>> ExecuteToolCallsAsync(
        List<ToolCall> toolCalls,
        ToolContext context,
        CancellationToken ct)
    {
        // Mechanical escalation barrier — turn-loop dispatch path. After a playbook abort the
        // session waits for genuine new direction (see ToolDispatcher for the executor-side
        // twin). Prose barriers were observed being ignored live: the model acknowledged an
        // abort and hand-rebuilt the aborted work tool-by-tool. Refusal cannot be reasoned
        // around; the model gets error results, makes no progress, and the turn ends.
        if (_session.Meta.AwaitingEscalationAck)
        {
            Log.Warn($"[OMA_ESCALATION] Blocking {toolCalls.Count} turn-loop tool call(s) — session is awaiting escalation acknowledgement");
            return toolCalls
                .Select(tc => ToolResult.Error(
                    $"Blocked: playbook work is suspended after an abort ({tc.Name} not executed). " +
                    "Do not retry with other tools — report status and wait for the user's direction."))
                .ToList();
        }

        var parallel = new List<(int Index, ToolCall Call, ITool Tool)>();
        var writeable = new List<(int Index, ToolCall Call, ITool Tool)>();

        for (var i = 0; i < toolCalls.Count; i++)
        {
            var call = toolCalls[i];
            var tool = _tools.Resolve(call.Name);
            if (tool is null)
            {
                writeable.Add((i, call, null!));
                continue;
            }

            if (tool.IsConcurrencySafe)
                parallel.Add((i, call, tool));
            else
                writeable.Add((i, call, tool));
        }

        var results = new ToolResult[toolCalls.Count];

        if (parallel.Count > 0)
        {
            await Task.WhenAll(parallel.Select(async item =>
            {
                var result = await ExecuteGuardedAsync(item.Call, item.Tool, context, ct);
                results[item.Index] = result;
            }));
        }

        foreach (var item in writeable)
        {
            if (item.Tool is null)
            {
                results[item.Index] = ToolResult.Error($"Unknown tool: {item.Call.Name}");
                continue;
            }

            results[item.Index] = await ExecuteGuardedAsync(item.Call, item.Tool, context, ct);
        }

        return [.. results];
    }

    private async Task<List<ToolResult>> ExecuteToolCallsWithInflightAsync(
        List<ToolCall> toolCalls,
        Dictionary<string, Task<ToolResult>> inFlightTasks,
        ToolContext context,
        CancellationTokenSource siblingAbortCts,
        CancellationToken ct)
    {





        var results = new ToolResult[toolCalls.Count];
        var parallelPending = new List<(int Index, ToolCall Call, ITool Tool)>();
        var writeable = new List<(int Index, ToolCall Call, ITool Tool)>();

        for (var i = 0; i < toolCalls.Count; i++)
        {
            var call = toolCalls[i];
            var tool = _tools.Resolve(call.Name);

            if (tool is null)
            {
                writeable.Add((i, call, null!));
                continue;
            }

            if (tool.IsConcurrencySafe)
            {

                if (!inFlightTasks.ContainsKey(call.Id))
                {
                    parallelPending.Add((i, call, tool));
                }
            }
            else
            {
                writeable.Add((i, call, tool));
            }
        }

        foreach (var item in parallelPending)
        {
            inFlightTasks[item.Call.Id] = Task.Run(
                () => ExecuteGuardedAsync(item.Call, item.Tool, context, siblingAbortCts.Token),
                siblingAbortCts.Token);
        }

        var failedAny = false;
        foreach (var call in toolCalls)
        {
            if (!inFlightTasks.TryGetValue(call.Id, out var task))
                continue;

            var index = toolCalls.IndexOf(call);
            try
            {
                results[index] = await task;

                if (results[index].Class == ResultClass.Crash && !failedAny)
                {
                    failedAny = true;
                    _output.WriteDebug($"[P2.4] {call.Name} crashed — aborting sibling tasks");
                    await siblingAbortCts.CancelAsync();
                }
            }
            catch (PendingUserResponseException)
            {
                // User interaction pending (permission, input, etc.) — propagate to turn runner to pause
                Log.Info($"[PENDING_RESPONSE] Tool {call.Name} paused for user response — re-throwing to turn runner");
                throw;
            }
            catch (OperationCanceledException) when (siblingAbortCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {

                results[index] = ToolResult.Cancelled($"{call.Name} cancelled (sibling abort)");
            }
            catch (Exception ex)
            {
                results[index] = ToolResult.Crash($"{call.Name} crashed: {ex.Message}", "Try with different parameters");
            }
        }

        foreach (var item in writeable)
        {

            ct.ThrowIfCancellationRequested();

            if (item.Tool is null)
            {
                results[item.Index] = ToolResult.Error($"Unknown tool: {item.Call.Name}");
                continue;
            }

            try
            {
                results[item.Index] = await ExecuteGuardedAsync(item.Call, item.Tool, context, ct);
            }
            catch (PendingUserResponseException)
            {
                // User interaction pending (permission, input, etc.) — propagate to turn runner to pause
                Log.Info($"[PENDING_RESPONSE] Tool {item.Call.Name} paused for user response — re-throwing to turn runner");
                throw;
            }
        }

        return [.. results];
    }

    private static string DescribeAbortingCall(ToolCall call)
    {
        if (!string.Equals(call.Name, "Playbook", StringComparison.OrdinalIgnoreCase))
            return call.Name;
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments);
            if (doc.RootElement.TryGetProperty("name", out var nameEl))
                return nameEl.GetString() ?? call.Name;
        }
        catch (JsonException) { }
        return call.Name;
    }

    private string DescribeDoomPattern(List<ToolCall> currentBatch)
    {
        var period = _doomLoop.LastPeriod ?? 1;
        var history = _doomLoop.RecentSignatures;
        var windowSize = Math.Min(history.Count, Math.Max(period * 2, 3));
        static string Trunc(string v, int max) => v.Length <= max ? v : v[..max] + "…";
        var window = history.TakeLast(windowSize).Select(s => Trunc(s, 120)).ToList();
        var batch = string.Join("+", currentBatch.Select(c => $"{c.Name}({Trunc(c.Arguments, 80)})"));
        return $"{string.Join(" → ", window)} (period {period}, current: {batch})";
    }

    private ToolContext BuildToolContext() => new()
    {
        ToolRegistry = _tools,
        Session = _session,
        Permissions = _permissions,
        Config = _config,
        WorkingDirectory = _config.WorkingDirectory,
        WriteOutput = text =>
        {
            _output.WriteMarkdown(text);
            if (_sink is not null) _ = _sink.OnSubAgentLogAsync(text);
        },
        AskUser = (question, ct) => _input.AskUserAsync(question, ct),
        AskUserWithOptions = (question, options, ct) => _input.AskUserAsync(question, options, ct),
        // Masked in-place secret prompt for the sudo elevation flow. Only a
        // truly interactive surface gets it: a redirected terminal would
        // "answer" three placeholder prompts, so the flow fails honestly
        // instead (null channel).
        AskSecret = _input.Interactive
            ? (question, ct) => _input.AskSecretAsync(question, ct)
            : null,
        FileHistory = _session.Meta.FileHistory,
        Cursors = _cursorStore,
        BeginResponse = _output.StartAssistantResponse,
        EndResponse = () => _output.EndAssistantResponse(),
        StreamText = text =>
        {
            _output.StreamText(text);
            if (_sink is not null) _ = _sink.OnSubAgentLogAsync(text);
        },
        OnDebug = msg => { _output.WriteDebug(msg); Log.Debug(msg); },
        Output = _output,
        Interaction = _interaction,
        AgentDepth = _agentDepth,
    };

    private async Task<ToolResult> ExecuteGuardedAsync(ToolCall call, ITool? tool, ToolContext context, CancellationToken ct)
    {
        if (tool is null)
            return ToolResult.Error($"Unknown tool: {call.Name}");

        var key = IdenticalOutputGuard.KeyFor(call);
        var nearKey = IdenticalOutputGuard.NearKeyFor(call);
        if (_identicalOutput.CheckBefore(key, nearKey) == IdenticalOutputAction.Block)
        {
            Log.Warn($"[IDENTICAL_OUTPUT] blocked {call.Name} — exact/near-identical call not executed");
            return ToolResult.Error($"Blocked: identical output unchanged; {call.Name} not executed. " +
                                    IdenticalOutputGuard.HintFor(call.Arguments, _config.WorkingDirectory));
        }

        var result = await _executor.ExecuteAsync(call, tool, context, ct);
        var action = _identicalOutput.RecordAfter(key, IdenticalOutputGuard.OutputForCompare(result.Content), nearKey);
        if (action != IdenticalOutputAction.Warn)
            return result;
        Log.Warn($"[IDENTICAL_OUTPUT] warn {call.Name} — {_identicalOutput.ConsecutiveIdentical} identical/near-identical results");
        var hint = IdenticalOutputGuard.HintFor(call.Arguments, _config.WorkingDirectory);
        return result with
        {
            RetryHint = string.IsNullOrEmpty(result.RetryHint) ? hint : result.RetryHint + "\n" + hint,
        };
    }
}

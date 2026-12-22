using System.Runtime.CompilerServices;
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
    private readonly ToolResultLog _toolLog;

    /// <summary>Operator tool-result log for this loop's session (never part of the model context).</summary>
    internal ToolResultLog ToolLog => _toolLog;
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
    private readonly Func<Utils.ModelReasoningProfile>? _reasoningProfile;

    private readonly DoomLoopDetector _doomLoop = new();
    private readonly IdenticalOutputGuard _identicalOutput;

    /// <summary>Tiered escalation state for the doom loop (nudge → strong nudge → escalate).</summary>
    private readonly DoomLoopState _doomLoopState = new();

    /// <summary>Explore/read budget + post-success wrap-up guard (nudge → finish per turn).</summary>
    private readonly ExploreBudgetTracker _exploreBudget;
    private readonly ArtifactReadGuard _artifactReads = new();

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

    /// <summary>
    /// True when the tokens consumed by the request so far (prompt + completion)
    /// fill the context window, leaving no room for further generation. A
    /// truncated response under these conditions is a context overflow, not an
    /// output-token limit hit.
    /// </summary>
    internal static bool IsContextExhausted(int promptTokens, int completionTokens, int contextSize, int margin = 16)
    {
        if (contextSize <= 0 || promptTokens <= 0)
            return false;
        return promptTokens + completionTokens >= contextSize - margin;
    }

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
        int maxIterations = Utils.ModelReasoningProfile.DefaultAgentMaxTurns,
        int agentDepth = 0,
        Func<string?>? dequeuePendingUserInput = null,
        Action<string>? onPendingUserInputInjected = null,
        Func<string?>? popPendingModeAction = null,
        PermissionStore? store = null,
        Func<Utils.ModelReasoningProfile>? reasoningProfile = null)
    {
        _llm = llm;
        _reasoningProfile = reasoningProfile;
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
        _compactor = compactor ?? new Compactor(llm, () => session.ContextSizeOr(config.Llm.ContextSize)) { Config = config };
        _checkpointer = checkpointer ?? new Checkpointer(llm, () => session.ContextSizeOr(config.Llm.ContextSize)) { Config = config };
        TokenEstimate.ImageTokens = config.Context.ImageTokensValue;
        _memoryStore = memoryStore;
        _hookRunner = hookRunner ?? new HookRunner(config, msg => _output.WriteWarning(msg));
        _journal = journal ?? TurnJournal.ForSession(session, config);
        _cursorStore = new CursorStore();
        _cache = cache ?? new ToolResultCache();
        _artifactStore = artifactStore ?? ArtifactStore.ForSession(session, config.DataDirectory);
        _toolLog = new ToolResultLog(config.Logging.ToolResults, _artifactStore.ArtifactDirectory);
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

    // Appends a session-state notice when the latest one in the context window does not match
    // the current mode and Host state. Earlier messages are never edited, so the prompt prefix
    // stays the same across mode and Host switches.
    private void AppendStateNoticeIfChanged(IReadOnlyList<string> planModeToolNames)
    {
        var hostOrders = _session.Meta.HostEnabled
            ? HostGatewayRegistry.Get(_session.Id)?.BuildStandingOrders()
            : null;
        var notice = ModeInstructions.StateNotice(
            _session.Meta.PlanMode, planModeToolNames, _session.Meta.HostEnabled, hostOrders);
        var latest = _checkpointer.BuildContextWindow(_session)
            .LastOrDefault(m => m.Role == MessageRole.User && ModeInstructions.IsStateNotice(m.Content));
        if (latest?.Content == notice) return;
        _session.AddMessage(InternalNotices.Note(notice));
        Log.Info($"[OMA_MODE] session-state notice appended: PlanMode={_session.Meta.PlanMode}; HostEnabled={_session.Meta.HostEnabled}");
    }

    public async Task RunTurnAsync(string userInput, IReadOnlyList<ContentPart>? imageParts, CancellationToken ct)
    {
        // Safe point: pick up preferences.json edits (git profiles, context thresholds).
        OpenMono.Config.UserPreferences.RefreshIfChanged(_config);
        // Safe point: pick up host-side backends.json / backend-secrets.json / settings.json edits.
        try { _config.BackendsReload?.Invoke(); }
        catch (Exception ex) { Log.Warn($"backends reload failed: {ex.Message}"); }
        _doomLoop.Reset();
        _doomLoopState.Reset();
        _identicalOutput.Reset();
        _exploreBudget.Reset();
        _artifactReads.Reset();
        // A fresh user message acknowledges any pending escalation barrier.
        _session.Meta.AwaitingEscalationAck = false;
        // Vision gate: an image can only be sent when the model can see it. When it
        // can't, keep the turn going with a text note in place of each image (and
        // tell the user) instead of dropping the turn or sending a request that fails.
        if (imageParts is { Count: > 0 } && !_config.VisionEnabled)
        {
            var dropped = imageParts.Count(p => p is ImagePart);
            imageParts = [.. ModelVision.ReplaceImages(imageParts)];
            _lastImageNoticeCount = Math.Max(_lastImageNoticeCount, dropped);
            _output.WriteWarning("Image attached but vision is not enabled — it was not sent; the model only got a note that an image was attached. Enable it with: openmono config set inference.vision_enabled true (the inference server must serve a vision-capable model, i.e. llama-server needs --mmproj).");
            Log.Info($"[OMA_VISION] {dropped} image(s) attached but vision disabled — replaced by a text note.");
        }
        _session.AddMessage(new Message {
            Role = MessageRole.User,
            Content = imageParts is { Count: > 0 }
                ? $"[{imageParts.Count} image(s)] {userInput}"
                : userInput,
            ContentParts = imageParts is { Count: > 0 }
                ? [new TextPart(userInput), .. imageParts]
                : null
        });
        _session.TurnCount++;
        await RunTurnInternalAsync(ct);
    }






    public Task ContinueTurnAsync(CancellationToken ct) => RunTurnInternalAsync(ct);

    // ACP builds a fresh loop per turn, so the "images dropped" watermark lives with the session.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SessionState, StrongBox<int>> ImageNoticeMarks = new();
    private StrongBox<int> ImageNoticeMark => ImageNoticeMarks.GetValue(_session, _ => new StrongBox<int>(0));
    private int _lastImageNoticeCount
    {
        get => ImageNoticeMark.Value;
        set => ImageNoticeMark.Value = value;
    }

    /// <summary>
    /// The client replaced <paramref name="count"/> image(s) with a text note because the
    /// model can't see them. Tell the user once per new batch of images (history keeps
    /// the images, so every later request drops them again — not worth a notice each time).
    /// </summary>
    private async Task NotifyImagesDroppedAsync(int count, bool learnedFromRejection)
    {
        if (count < _lastImageNoticeCount) _lastImageNoticeCount = count;
        if (count <= _lastImageNoticeCount && !learnedFromRejection) return;
        _lastImageNoticeCount = count;
        var notice = ModelVision.NoticeForUser(count);
        _output.WriteWarning(notice);
        if (_sink is not null)
            await _sink.OnTextDeltaAsync("⚠ " + notice + "\n\n");
    }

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
                    await _sink.OnToolEndAsync(call.Id, call.Name, ok: false, durationMs: 0.0,
                        reason: "Permission denied by user.", errorCode: ToolEndCodes.PermissionDenied);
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
        _session.AddMessage(InternalNotices.Note(barrier));
        _session.Meta.AwaitingEscalationAck = true;
        _journal.FinishTurn($"playbook_aborted:{result.ErrorCode ?? "aborted"}");
        if (_sink is not null)
        {
            await _sink.OnSubAgentLogAsync($"Playbook '{playbookName}' aborted — escalation barrier appended.");
            await _sink.OnEscalatedAsync("playbook_aborted", playbookName, result.ErrorCode);
        }
    }

    /// <summary>
    /// When startup resolution left the context size unknown, re-probe the server once before
    /// the turn (it may not have been up at startup). If it is still unknown, end the turn with
    /// guidance instead of sending a request whose size budget we cannot know. (Unresolved —
    /// resolution has not run, e.g. a host driving the loop directly — is not blocked.)
    /// </summary>
    private async Task<bool> EnsureContextSizeKnownAsync(CancellationToken ct)
    {
        // A session loaded from disk (ACP load, resume) goes through the switch pipeline's
        // window step once: re-resolve for the backend serving it and flag a fold when the
        // window is smaller than the one it last ran with.
        if (_session.Meta.WindowReconcilePending && _session.Settings is { } settings)
        {
            try
            {
                var oldWindow = _session.Meta.PersistedContextSize ?? 0;
                await settings.ReconcileContextWindowAsync(
                    oldWindow,
                    resolveWindow: async c =>
                    {
                        // Seeds from startup detection on the default backend (no probe);
                        // probes a non-default backend with that backend's key.
                        await ContextResolver.Shared.EnsureSessionContextAsync(_session, _config, c);
                        return _session.EffectiveContext;
                    },
                    fallbackContextSize: () => _config.Llm.ContextSize,
                    estimateForward: () => TokenEstimate.EstimatePayload(_checkpointer.BuildContextWindow(_session)),
                    ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _session.Meta.WindowReconcilePending = false;
                Log.Debug($"Context window reconcile after load failed ({ex.GetType().Name})");
            }
        }

        // Per-session: the window belongs to the backend serving this session, not to the
        // process. Seeds from the startup detection on the default backend, otherwise probes
        // the session backend with that backend's key.
        if (_session.EffectiveContext is { Size: > 0 })
            return true;
        try
        {
            var size = await ContextResolver.Shared.EnsureSessionContextAsync(_session, _config, ct);
            if (size > 0)
            {
                if (_session.EffectiveContext is { Source: ContextSizeSource.Server } eff
                    && _config.Llm.ContextSizeSource == ContextSizeSource.Unknown)
                    _output.WriteInfo($"Context size detected: {size} ({eff.Endpoint}).");
                return true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Debug($"Context-size re-detection failed ({ex.GetType().Name})");
        }

        // A host driving the loop directly with a known global size is not blocked.
        if (_session.EffectiveContext is null && _config.Llm.ContextSizeSource != ContextSizeSource.Unknown)
            return true;

        _output.WriteError(ContextSizeResolver.UnknownContextGuidance);
        return false;
    }

    /// <summary>The context window of the backend serving this session (falls back to the startup value).</summary>
    private int EffectiveContextSize => _session.ContextSizeOr(_config.Llm.ContextSize);

    /// <summary>Server-reported prompt size of the last request and the history it covered.</summary>
    private PromptSnapshot? _promptSnapshot;

    /// <summary>
    /// Forward estimate for the trigger checks: chars/4 over the window + all tool definitions,
    /// replaced by the server's prompt_tokens (+ estimate of messages added since) when that
    /// measurement still describes a prefix of the current history.
    /// </summary>
    private (int Forward, int ToolDefTokens) EstimateForward()
    {
        var toolDefs = _tools.BuildToolDefinitionsFor(_tools.All.Select(t => t.Name));
        var toolDefTokens = ContextBudget.ToolDefTokens(toolDefs);
        // chars/4 under-counts dense content; scale it by the prompt_tokens/estimate ratio the
        // server last reported (1-4x) until a fresh server measurement replaces it below.
        var charEstimate = CalibrateEstimate(
            TokenEstimate.EstimatePayload(_checkpointer.BuildContextWindow(_session), toolDefs, ActiveModel), _serverTokenRatio);
        _session.Meta.ToolDefTokens = toolDefTokens;
        return (ContextBudget.PreferReported(charEstimate, _promptSnapshot, _session), toolDefTokens);
    }

    /// <summary>Live window probe used at turn start and before retries (null = /props probe).</summary>
    public ContextWindowProbe.Probe? LiveContextProbe { get; set; }

    /// <summary>
    /// Re-measures the session's window (see <see cref="ContextWindowProbe"/>). Never throws
    /// except on cancellation; a failed probe keeps the last known value. When the window shrank
    /// and no settings pipeline is attached, the pre-turn fold is requested directly.
    /// </summary>
    private async Task<ContextWindowProbe.Refresh> RefreshLiveContextAsync(string reason, CancellationToken ct)
    {
        try
        {
            var r = await ContextWindowProbe.RefreshAsync(_session, _config, ContextResolver.Shared.Registry, LiveContextProbe, ct);
            if (r.Changed)
            {
                _output.WriteDebug($"[OMA_CTX] {reason}: window {r.OldSize} -> {r.NewSize}");
                if (r.Shrank && _session.Settings is null)
                {
                    _session.Meta.WindowReconcilePending = false;
                    _session.Meta.PendingContextShrink = true;
                }
            }
            return r;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Debug($"[OMA_CTX] {reason}: live window refresh failed ({ex.GetType().Name})");
            return default;
        }
    }

    private async Task RunTurnInternalAsync(CancellationToken ct)
    {
        if (!await EnsureContextSizeKnownAsync(ct))
            return;
        // Measure the window live at the start of every turn: the server can be restarted with
        // a different n_ctx at any time. A shrink is reconciled (and folded) before sending.
        await RefreshLiveContextAsync("turn start", ct);
        if (_session.Meta.WindowReconcilePending && !await EnsureContextSizeKnownAsync(ct))
            return;

        _doomLoop.Reset();
        _exploreBudget.Reset();
        _artifactReads.Reset();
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

        // Too-large user input is moved to a file (pointer left in place) before anything is
        // estimated or sent, so it never reaches the server whole.
        await SpillOversizedUserMessagesAsync(ct);

        // Safe point: pick up a threshold change made while the agent runs (never inside a summary).
        ContextThresholdsLive.For(_config).Refresh();
        var (preForwardEstimate, preToolDefTokens) = EstimateForward();
        _output.WriteDebug($"[OMA_TRIGGER] pre-turn forward={preForwardEstimate} contextSize={EffectiveContextSize} ratio={_serverTokenRatio:0.00} " +
                           $"checkpointAt={_checkpointer.CheckpointThreshold(preToolDefTokens)} compactAt={_compactor.CompactionThreshold(preToolDefTokens)}");

        // A summary that fails (checkpoint or compaction) leaves the history as it was; the turn
        // carries on when the window still fits, and the failed fold is not retried this turn.
        var checkpointFailedThisTurn = false;
        var compactionFailedThisTurn = false;
        if (_checkpointer.NeedsCheckpoint(_session, preForwardEstimate, preToolDefTokens))
        {
            if (await TryCheckpointAsync("pre-turn", preForwardEstimate, preToolDefTokens, ct) == FoldResult.Failed)
                checkpointFailedThisTurn = true;
            // A checkpoint keeps recent turns verbatim and can free too little: re-measure and
            // compact when the window is still over the compaction threshold, instead of
            // leaving it to the overflow ladder (which can drop the user's message).
            // Safe point again (the summary is done): a threshold change made meanwhile applies
            // to the compaction check below.
            ContextThresholdsLive.For(_config).Refresh();
            (preForwardEstimate, preToolDefTokens) = EstimateForward();
        }

        if (_compactor.NeedsCompaction(_checkpointer.BuildContextWindow(_session), preForwardEstimate, preToolDefTokens))
        {
            if (await TryAutoCompactAsync(preForwardEstimate, "pre-turn", ct) == FoldResult.Failed)
                compactionFailedThisTurn = true;
            if (TryAbortIfStillOverflows())
                return;
        }

        // A backend/model switch in this or another process marked the session as
        // possibly over the NEW window (SessionSettings.ApplyBackendModelAsync).
        // The effective window was re-resolved at turn start above and the
        // checkpoint/compaction triggers just ran against it — consume the marker
        // either way so the check happens exactly once per switch.
        if (_session.Meta.PendingContextShrink is not null)
        {
            _output.WriteDebug($"[OMA_TRIGGER] pending_context_shrink consumed — window={EffectiveContextSize}");
            _session.Meta.PendingContextShrink = null;
        }

        var thinking = _session.Meta.ThinkingEnabled;
        var thinkingLevel = _session.Meta.ThinkingLevel ?? "off";
        // One resolver for every surface (capability cache keyed by the endpoint this session
        // actually resolves to; the startup probe only for the default endpoint). Levels come
        // from the server probe only — no probe means no reasoning params are sent.
        var profile = _reasoningProfile?.Invoke() ?? Llm.ReasoningResolver.Profile(
            _config, _session.EffectiveContext?.Endpoint ?? _config.Llm.Endpoint, ActiveModel);

        // Optional per-mode sampling overrides (llm.sampling_overrides). Null
        // fields keep the effective value: an explicit llm setting, else the
        // Qwen4 profile, else the class default. A non-Qwen4 thinking sampler
        // still replaces temperature and top_p while thinking is on.
        var samplingOverride = thinking
            ? _config.Llm.SamplingOverrides?.Thinking
            : _config.Llm.SamplingOverrides?.NonThinking;
        var sampling = Utils.ModelReasoningProfile.EffectiveSampling(
            _config.Llm, ActiveModel, profile, thinking, samplingOverride);
        // llm.reasoning_effort seeds the session and is the fallback when the
        // session has no level. A Qwen4 name with that key unset uses high.
        // The session's live /think toggle and level decide the request.
        var configuredEffort = Utils.ModelReasoningProfile.SeedReasoningEffort(_config.Llm, ActiveModel);
        var effort = Utils.ModelReasoningProfile.SelectRequestEffort(profile, configuredEffort, thinkingLevel, thinking);
        var requestEffort = effort.Effort;
        // enableThinking follows the session flag once the effort is resolved.
        // Sampler overrides stay tied to the session flag.
        var enableThinking = thinking || Utils.ModelReasoningProfile.IsActiveEffort(requestEffort);

        var options = new LlmOptions
        {
            Model = ActiveModel,
            MaxTokens = sampling.MaxOutputTokens,
            TopP = sampling.TopP,
            TopK = samplingOverride?.TopK ?? _config.Llm.TopK,
            MinP = samplingOverride?.MinP ?? _config.Llm.MinP,
            RepetitionPenalty = samplingOverride?.RepetitionPenalty ?? _config.Llm.RepetitionPenalty,

            Temperature = sampling.Temperature,
            PresencePenalty = samplingOverride?.PresencePenalty
                ?? (thinking ? 0.0 : _config.Llm.PresencePenalty),
            // Unprobed (Kind None) normally sends no reasoning params. When
            // llm.reasoning_effort is configured and the session turned thinking
            // off, send enable_thinking=false explicitly so the client also sends
            // reasoning_effort "none"; otherwise the server falls back to its own
            // --reasoning-effort default.
            EnableThinking = profile.Kind == Utils.ReasoningKind.None && requestEffort is null
                ? (!thinking && !string.IsNullOrWhiteSpace(_config.Llm.ReasoningEffort) ? false : (bool?)null)
                : enableThinking,
            ReasoningEffort = requestEffort,
            ReasoningEffortVerified = effort.Verified,
            PreserveThinking = profile.PreserveThinking && thinking,
            OnImagesDropped = NotifyImagesDroppedAsync,
        };

        var maxIterations = Utils.ModelReasoningProfile.EffectiveMaxTurns(_config.Llm, ActiveModel, _maxIterations);
        // Mid-turn folds restart the iteration counter (i = -1), so a pathological payload
        // could fold forever. Cap the folds per turn.
        const int MaxMidTurnFolds = 32;
        var midTurnFolds = 0;
        var overflowRecoveredThisTurn = false;
        // Thinking-only stall recovery (see the outputTruncated branch below): how many
        // recovery retries this turn has already spent, and the downgraded options used
        // for the single retry round that follows a stall.
        var stallRecoveries = 0;
        var stallRecoveryCap = _config.Llm.StallRecoveryRetries;
        LlmOptions? degradedOptions = null;
        var streamResetRecoveredThisTurn = false;
        var overflowAttempts = 0;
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

                await SpillOversizedUserMessagesAsync(ct);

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

                ContextThresholdsLive.For(_config).Refresh();
                var (iterForwardEstimate, iterToolDefTokens) = EstimateForward();
                _output.WriteDebug($"[OMA_TRIGGER] mid-turn forward={iterForwardEstimate} contextSize={EffectiveContextSize} ratio={_serverTokenRatio:0.00}");
                var foldedThisIteration = false;
                var foldAttempted = false;
                if (midTurnFolds < MaxMidTurnFolds && !checkpointFailedThisTurn
                    && _checkpointer.NeedsCheckpoint(_session, iterForwardEstimate, iterToolDefTokens))
                {
                    midTurnFolds++;
                    foldAttempted = true;
                    if (await TryCheckpointAsync("mid-turn", iterForwardEstimate, iterToolDefTokens, ct) == FoldResult.Failed)
                        checkpointFailedThisTurn = true;
                    else
                        foldedThisIteration = true;
                    ContextThresholdsLive.For(_config).Refresh();
                    (iterForwardEstimate, iterToolDefTokens) = EstimateForward();
                }

                if (midTurnFolds < MaxMidTurnFolds && !compactionFailedThisTurn
                    && _compactor.NeedsCompaction(_checkpointer.BuildContextWindow(_session), iterForwardEstimate, iterToolDefTokens))
                {
                    midTurnFolds++;
                    foldAttempted = true;
                    var compacted = await TryAutoCompactAsync(iterForwardEstimate, "mid-turn", ct);
                    if (compacted == FoldResult.Failed)
                        compactionFailedThisTurn = true;
                    else if (compacted == FoldResult.Folded)
                        foldedThisIteration = true;
                }
                else if (midTurnFolds >= MaxMidTurnFolds &&
                         (_checkpointer.NeedsCheckpoint(_session, iterForwardEstimate) ||
                          _compactor.NeedsCompaction(_checkpointer.BuildContextWindow(_session), iterForwardEstimate)))
                {
                    Log.Warn($"[OMA_TRIGGER] mid-turn folding capped at {MaxMidTurnFolds} per turn — not folding further (forward={iterForwardEstimate})");
                }

                // Same rule as the pre-turn and manual paths: when folding could not bring the
                // window under the context size, end the turn with a clear error instead of
                // sending a request that cannot fit (the overflow ladder would then drop the
                // user's message). The history stays valid; the next turn folds this one away.
                if (foldAttempted && TryAbortIfStillOverflows())
                {
                    _journal.FinishTurn("context_overflow");
                    await EmitTurnUsageAsync();
                    return;
                }

                if (foldedThisIteration)
                {
                    _doomLoop.Reset();
                    i = -1; continue;
                }
            }

            if (i > 0)
                _output.WriteDebug($"[Turn] Iteration {i + 1}/{maxIterations}");

            // One constant, sorted tool list in every mode and Host state, so the tool block at the
            // head of the prompt does not change. Plan mode and Host off are enforced when a call
            // runs (LocalToolExecutor); the session-state notice tells the model what is allowed.
            var allowedToolNames = (_toolSubset?.Select(t => t.Name) ?? _tools.All.Select(t => t.Name)).ToArray();
            // Plan mode allows read-only tools, plus HostExec while Host is on: the executor gate
            // (PlanModePolicy.HostCommandAllowedInPlanMode) lets only read-only host inspection through.
            var planModeToolNames = allowedToolNames
                .Where(n => _tools.Resolve(n)?.IsReadOnly == true ||
                            (_session.Meta.HostEnabled && string.Equals(n, "HostExec", StringComparison.OrdinalIgnoreCase)))
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();
            var toolDefs = _tools.BuildToolDefinitionsFor(allowedToolNames);

            AppendStateNoticeIfChanged(planModeToolNames);

            // A copy: BuildContextWindow can return session.Messages itself.
            var contextWindow = new List<Message>(_checkpointer.BuildContextWindow(_session));
            Log.Info($"[OMA_MODE] turn {_session.TurnCount}: PlanMode={_session.Meta.PlanMode}; " +
                     $"HostEnabled={_session.Meta.HostEnabled}; tools offered={allowedToolNames.Length}");

            // Log context window composition for debugging
            var systemMsgs = contextWindow.Count(m => m.Role == MessageRole.System);
            var userMsgs = contextWindow.Count(m => m.Role == MessageRole.User);
            var assistantMsgs = contextWindow.Count(m => m.Role == MessageRole.Assistant);
            var toolMsgs = contextWindow.Count(m => m.Role == MessageRole.Tool);
            Log.Info($"[OMA_CONTEXTWINDOW] Sending to LLM: system={systemMsgs} user={userMsgs} assistant={assistantMsgs} tool={toolMsgs} total={contextWindow.Count}");

            var requestPromptEstimate = TokenEstimate.EstimatePayload(contextWindow, toolDefs, ActiveModel);
            {
                var reqToolDefTokens = ContextBudget.ToolDefTokens(toolDefs);
                var ctxSize = EffectiveContextSize;
                var pct = ctxSize > 0 ? (double)requestPromptEstimate / ctxSize : 0;
                Log.Info($"[OMA_TOKENEST] forward={requestPromptEstimate} contextSize={ctxSize} pct={pct:P0} " +
                         $"compactAt={_compactor.CompactionThreshold(reqToolDefTokens)} checkpointAt={_checkpointer.CheckpointThreshold(reqToolDefTokens)}");
                _output.WriteDebug($"[OMA_TOKENEST] forward={requestPromptEstimate} tokens (~{pct:P0} of {ctxSize} window)");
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

            var roundOptions = (degradedOptions ?? options) with
            {
                // Client-level retries (transient errors, image/reasoning recoveries) re-measure too.
                BeforeRetry = async c => { await RefreshLiveContextAsync("client retry", c); },
            };
            degradedOptions = null;
            // Never ask for more output than the window has left after this prompt
            // (prompt + max_tokens must fit ctx), but always allow a usable minimum.
            var clampedMaxTokens = ContextBudget.ClampMaxTokens(EffectiveContextSize, requestPromptEstimate, roundOptions.MaxTokens);
            if (clampedMaxTokens != roundOptions.MaxTokens)
            {
                Log.Info($"[OMA_TOKENEST] max_tokens clamped {roundOptions.MaxTokens} -> {clampedMaxTokens} (prompt ~{requestPromptEstimate} of {EffectiveContextSize})");
                roundOptions = roundOptions with { MaxTokens = clampedMaxTokens };
            }
            var sentMessageCount = _session.Messages.Count;
            var sentLastMessage = sentMessageCount > 0 ? _session.Messages[^1] : null;
            var sentCheckpointCount = _session.Checkpoints.Count;

            var preSendEstimate = TokenEstimate.EstimatePayload(contextWindow, toolDefs, ActiveModel);

            try
            {
            // A request that cannot fit is handled like a server overflow without being sent.
            if (EffectiveContextSize > 0 && preSendEstimate > EffectiveContextSize)
                throw new ContextOverflowException(
                    $"estimated request (~{preSendEstimate} tokens) exceeds the context window ({EffectiveContextSize} tokens)");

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
            catch (ContextOverflowException overflow)
            {
                overflowAttempts++;
                overflowRecoveredThisTurn = true;
                Log.Warn($"[OMA_OVERFLOW] context overflow (attempt {overflowAttempts}): {overflow.Message}");
                if (overflowAttempts == 1)
                {
                    // The server can count more tokens than the local estimate, so the
                    // single-message cap is scaled by the ratio it reported, then the
                    // conversation is compacted and retried.
                    _output.WriteWarning("Context overflow — making room and retrying…");
                    // Always re-measure before compacting: the server may now serve a smaller window.
                    await RefreshLiveContextAsync("overflow", ct);
                    await SpillOversizedUserMessagesAsync(ct, maxTokensOverride: InputBudget.CalibratedCap(EffectiveContextSize, preSendEstimate, InputBudget.ServerPromptTokens(overflow.Message)));
                    await TryCompactForOverflowAsync(TokenEstimate.EstimatePayload(contextWindow, toolDefs, ActiveModel), ct);
                    _doomLoop.Reset();
                    i = -1;
                    continue;
                }
                if (overflowAttempts >= 2)
                    await RefreshLiveContextAsync("overflow", ct);
                if (overflowAttempts == 2 && await RollBackToLatestUserMessageAsync(spill: true, ct))
                {
                    _output.WriteWarning("Context overflow — moved your message to a file and retrying…");
                    _doomLoop.Reset();
                    i = -1;
                    continue;
                }
                await RollBackToLatestUserMessageAsync(spill: false, ct);
                var msg = $"This message could not fit in the model's context window ({EffectiveContextSize:N0} tokens) even after compacting the conversation, so it was removed from the conversation. The session is still usable: send a shorter message, or put the content in a file and ask me to read it.";
                _output.WriteError(msg);
                if (_sink is not null) await _sink.OnTextDeltaAsync("⚠ " + msg);
                _journal.FinishTurn("context_overflow");
                await EmitTurnUsageAsync();
                return;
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
                _session.AddMessage(InternalNotices.Note(resetNotice));
                if (_sink is not null) _ = _sink.OnSubAgentLogAsync(resetNotice);
                await RefreshLiveContextAsync("stream reset retry", ct);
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
                if (accumPromptTokens > 0)
                    _serverTokenRatio = Math.Clamp((double)accumPromptTokens / Math.Max(1, preSendEstimate), 1.0, 4.0);
                _session.Meta.TokenTracker?.RecordUsage(accumPromptTokens, accumCompletionTokens);
                if (accumPromptTokens > 0)
                    _promptSnapshot = new PromptSnapshot(accumPromptTokens, sentMessageCount, sentLastMessage, sentCheckpointCount);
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

            if (outputTruncated && hasUsage && !overflowRecoveredThisTurn
                && IsContextExhausted(accumPromptTokens, accumCompletionTokens, EffectiveContextSize))
            {
                // The context filled up mid-generation: treat it as a context
                // overflow and compact rather than retrying with smaller output.
                overflowRecoveredThisTurn = true;
                Log.Warn("[OMA_OVERFLOW] context filled during generation — compacting and retrying once");
                _output.WriteWarning("Context overflow — compacting and retrying...");
                await RefreshLiveContextAsync("overflow", ct);
                await TryAutoCompactAsync(accumPromptTokens, "overflow", ct);
                _doomLoop.Reset();
                i = -1;
                continue;
            }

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
                    await RefreshLiveContextAsync("stall retry", ct);

                    var stallAssistantContent = assistantMsg.Content ?? "[Response was truncated by the output token limit before any text could be produced.]";
                    _session.AddMessage(new Message
                    {
                        Role = MessageRole.User,
                        IsInternal = true,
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
                    IsInternal = true,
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
                _session.AddMessage(InternalNotices.Note(DoomLoopPrompts.NudgeWithPattern(names, tier, pattern, _doomLoopState.ConsecutiveHits)));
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
                // Awaited so the notice lands in order in the extension, before any reply below.
                if (_sink is not null) await _sink.OnSubAgentLogAsync(budgetMsg);

                if (budgetAction is ExploreBudgetAction.Finish or ExploreBudgetAction.PostSuccessFinish)
                {
                    await siblingAbortCts.CancelAsync();
                    _session.AddMessage(InternalNotices.Note(budgetMsg));
                    var finishReason = budgetAction == ExploreBudgetAction.Finish
                        ? "explore_without_act" : "post_success_wander";
                    // One last tool-less model reply so the turn never ends silently.
                    await WriteGuardStopReplyAsync(options, finishReason, ct);
                    _journal.FinishTurn(finishReason);
                    await EmitTurnUsageAsync();
                    return;
                }

                _session.AddMessage(InternalNotices.Note(budgetMsg));
            }

            // ReadOutput with ids that were never saved: every retry uses a fresh made-up id, so the
            // tool+args doom-loop detector never fires. Count the failures themselves and steer, then stop.
            var artifactAction = _artifactReads.OnBatch(toolCalls, results);
            if (artifactAction != ArtifactReadAction.None)
            {
                var failures = _artifactReads.Failures;
                var artifactMsg = artifactAction switch
                {
                    ArtifactReadAction.Nudge => ArtifactReadPrompts.Nudge(failures),
                    ArtifactReadAction.StrongNudge => ArtifactReadPrompts.StrongNudge(failures),
                    _ => ArtifactReadPrompts.Finish(failures),
                };
                Log.Warn($"[ARTIFACT_READ] {artifactAction} after {failures} failed ReadOutput calls turn={_session.TurnCount}");
                _output.WriteWarning(artifactMsg);
                if (_sink is not null) await _sink.OnSubAgentLogAsync(artifactMsg);

                if (artifactAction == ArtifactReadAction.Finish)
                {
                    await siblingAbortCts.CancelAsync();
                    _session.AddMessage(InternalNotices.Note(artifactMsg));
                    await WriteGuardStopReplyAsync(options, "artifact_read_loop", ct);
                    _journal.FinishTurn("artifact_read_loop");
                    await EmitTurnUsageAsync();
                    return;
                }

                _session.AddMessage(InternalNotices.Note(artifactMsg));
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
                        IsInternal = true,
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

    /// <summary>
    /// After a turn guard stops the turn (the stop notice is already the last User message),
    /// asks the model once more with no tools offered so it can tell the user what it learned
    /// and what it needs. The reply streams like any assistant text. If the call fails or
    /// returns no text, a short fallback reply naming the reason is emitted instead, so the
    /// frontend always gets a final message.
    /// </summary>
    internal async Task WriteGuardStopReplyAsync(LlmOptions options, string reason, CancellationToken ct)
    {
        var text = new StringBuilder();
        string? failure = null;
        var started = false;
        try
        {
            var window = new List<Message>(_checkpointer.BuildContextWindow(_session));
            var estimate = TokenEstimate.EstimatePayload(window, null, ActiveModel);
            if (EffectiveContextSize > 0 && estimate >= EffectiveContextSize)
                throw new ContextOverflowException(
                    $"estimated request (~{estimate} tokens) exceeds the context window ({EffectiveContextSize} tokens)");

            var maxTokens = ContextBudget.ClampMaxTokens(EffectiveContextSize, estimate, Math.Min(options.MaxTokens, 1024));
            var opts = options with { MaxTokens = maxTokens, BeforeRetry = null };
            await foreach (var chunk in _llm.StreamChatAsync(window, tools: null, opts, ct))
            {
                // Tool calls are ignored: none were offered and the turn is over.
                if (chunk.TextDelta is not { Length: > 0 } delta) continue;
                if (!started)
                {
                    _output.StartAssistantResponse();
                    started = true;
                }
                text.Append(delta);
                _output.StreamText(delta);
                if (_sink is not null) await _sink.OnTextDeltaAsync(delta);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            failure = ex.Message;
            Log.Warn($"[OMA_GUARD] stop reply failed ({reason}): {ex.Message}");
        }

        if (text.Length == 0)
        {
            var fallback = GuardStopFallback(reason, failure);
            if (!started)
            {
                _output.StartAssistantResponse();
                started = true;
            }
            text.Append(fallback);
            _output.StreamText(fallback);
            if (_sink is not null) await _sink.OnTextDeltaAsync(fallback);
        }

        if (started) _output.EndAssistantResponse();
        _session.AddMessage(new Message { Role = MessageRole.Assistant, Content = text.ToString() });
    }

    internal static string GuardStopFallback(string reason, string? failure)
    {
        var why = reason switch
        {
            "explore_without_act" => "too many read/explore tool calls in a row without a change or a plan",
            "post_success_wander" => "the change already succeeded and the turn kept going past the allowed follow-up calls",
            "artifact_read_loop" => "ReadOutput kept being called with artifact ids that do not exist",
            _ => reason,
        };
        var detail = string.IsNullOrWhiteSpace(failure) ? "" : $" (a summary could not be generated: {failure})";
        return $"I stopped this turn ({reason}): {why}{detail}. Tell me how you'd like to continue, " +
               "or send a follow-up message and I'll pick up from here.";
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

    private async Task<string> StoreContentReplacementAsync(
        string toolName, string content, CancellationToken ct)
    {
        var dir = ContentCache.SessionDir(_config.DataDirectory, _session.Id);
        Directory.CreateDirectory(dir);

        var guid = Guid.NewGuid().ToString("N")[..8];
        var fileName = $"{toolName}_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{guid}.txt";
        var path = Path.Combine(dir, fileName);
        await File.WriteAllTextAsync(path, content, ct);
        return path;
    }

    /// <summary>
    /// Replaces user messages that are too large for one request with a pointer
    /// to the saved file, in place: the turn keeps its position in history, so
    /// earlier messages and the prompt prefix stay the same. An older stuck
    /// message is healed the same way on the next turn.
    /// </summary>
    private async Task<bool> SpillOversizedUserMessagesAsync(CancellationToken ct, int? maxTokensOverride = null, bool forceLatest = false)
    {
        var systemMessages = _session.Messages
            .Where(m => m.Role == MessageRole.System)
            .DefaultIfEmpty(new Message { Role = MessageRole.System, Content = "" })
            .ToList();
        var baseTokens = TokenEstimate.EstimatePayload(
            systemMessages,
            _tools.BuildToolDefinitionsFor(_tools.All.Select(t => t.Name)),
            ActiveModel);

        var maxTokens = maxTokensOverride ?? InputBudget.MaxSingleMessageTokens(EffectiveContextSize, baseTokens, _config.Llm.MaxOutputTokens);

        var latestUser = -1;
        for (var idx = _session.Messages.Count - 1; idx >= 0; idx--)
        {
            var m = _session.Messages[idx];
            if (m.Role == MessageRole.User && !ModeInstructions.IsStateNotice(m.Content))
            {
                latestUser = idx;
                break;
            }
        }

        var spilled = false;
        for (var i = 0; i < _session.Messages.Count; i++)
        {
            var m = _session.Messages[i];
            if (m.Role != MessageRole.User || ModeInstructions.IsStateNotice(m.Content) || InputBudget.IsSpilled(m.Content))
                continue;

            var textPart = m.ContentParts?.OfType<TextPart>().FirstOrDefault();
            var text = textPart is not null ? textPart.Text : m.Content ?? "";
            var tokens = TokenEstimator.EstimateForChars(text.Length);

            var shouldSpill = tokens > maxTokens
                || (forceLatest && i == latestUser && text.Length > 2000);
            if (!shouldSpill)
                continue;

            var path = await StoreContentReplacementAsync("user-input", text, ct);
            var pointer = InputBudget.BuildPointer(text, path, tokens, maxTokens);

            var imageCount = m.ContentParts?.OfType<ImagePart>().Count() ?? 0;
            var newContent = imageCount > 0 ? $"[{imageCount} image(s)] " + pointer : pointer;

            var newParts = m.ContentParts is null
                ? null
                : (IReadOnlyList<ContentPart>)m.ContentParts.Select(p => p is TextPart ? new TextPart(pointer) : p).ToList();

            _session.Messages[i] = m with { Content = newContent, ContentParts = newParts };

            Log.Warn($"[OMA_OVERSIZE] user message {i} spilled: chars={text.Length} est={tokens} max={maxTokens} -> {path}");
            var notice = InputBudget.NoticeForUser(text.Length, tokens, path);
            _output.WriteWarning(notice);
            if (_sink is not null)
                await _sink.OnTextDeltaAsync(notice + "\n\n");

            spilled = true;
        }

        return spilled;
    }

    public async Task RunManualCompactionAsync(string? customInstructions, CancellationToken ct)
    {
        var lastPromptTokens = _session.Meta.TokenTracker?.LastPromptTokens ?? 0;
        try
        {
            await RunCompactionAsync(lastPromptTokens, customInstructions, ct, reason: "manual");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn($"[Compact] manual compaction failed: {ex.GetType().Name}: {ex.Message}");
            _output.WriteError($"Compaction failed: {ex.Message} Nothing was removed from the conversation.");
            return;
        }
        TryAbortIfStillOverflows();
    }

    private Task TryCompactForOverflowAsync(int estimate, CancellationToken ct)
        => TryAutoCompactAsync(estimate, "overflow", ct);

    private enum FoldResult { Folded, Skipped, Failed }

    /// <summary>
    /// Runs one automatic checkpoint. A failure (no usable summary, the summary request
    /// itself too large, …) leaves the history untouched and is reported as a non-fatal notice;
    /// the caller decides whether the turn can go on. Only cancellation propagates.
    /// </summary>
    private async Task<FoldResult> TryCheckpointAsync(string trigger, int forwardEstimate, int toolDefTokens, CancellationToken ct)
    {
        _output.WriteDebug($"[Checkpoint] Triggered {trigger} — messages={_session.Messages.Count} forward={forwardEstimate}");
        _session.Meta.IsCheckpointing = true;
        _output.ShowWaitingIndicator("Checkpointing");
        var cpSw = Stopwatch.StartNew();
        CheckpointEntry entry;
        try
        {
            if (_sink is not null)
                await _sink.OnCheckpointStartedAsync(trigger, forwardEstimate);
            entry = await _checkpointer.CreateCheckpointAsync(_session, ct, forwardEstimate, toolDefTokens);
            cpSw.Stop();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cpSw.Stop();
            _output.WriteDebug($"[Checkpoint] Failed {trigger} — {ex.GetType().Name}");
            await NotifyFoldFailedAsync("Checkpoint", trigger, ex);
            return FoldResult.Failed;
        }
        finally
        {
            _session.Meta.IsCheckpointing = false;
            _output.ClearWaitingIndicator();
        }
        await RenderCheckpoint(entry, cpSw.Elapsed, trigger);
        _output.WriteDebug($"[Checkpoint] Done — effective window={_checkpointer.BuildContextWindow(_session).Count} messages");
        return FoldResult.Folded;
    }

    /// <summary>
    /// Runs one automatic compaction with the same handling on every path (pre-turn, mid-turn,
    /// overflow recovery): a failure leaves the history untouched and is reported as a notice.
    /// </summary>
    private async Task<FoldResult> TryAutoCompactAsync(int estimate, string trigger, CancellationToken ct)
    {
        try
        {
            return await RunCompactionAsync(estimate, customInstructions: null, ct, reason: "auto")
                ? FoldResult.Folded
                : FoldResult.Skipped;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex is ContextOverflowException)
                Log.Warn($"[OMA_OVERFLOW] compaction could not run: {ex.Message}");
            await NotifyFoldFailedAsync("Compaction", trigger, ex, sinkAlreadyTold: true);
            return FoldResult.Failed;
        }
    }

    private async Task NotifyFoldFailedAsync(string kind, string trigger, Exception ex, bool sinkAlreadyTold = false)
    {
        Log.Warn($"[OMA_FOLD] {kind} failed ({trigger}): {ex.GetType().Name}: {ex.Message}");
        var notice = $"{kind} failed: {ex.Message} Nothing was removed from the conversation; continuing with the full history.";
        _output.WriteWarning("⚠ " + notice);
        if (_sink is not null && !sinkAlreadyTold)
            await _sink.OnSubAgentLogAsync(notice);
    }

    /// <summary>
    /// Rolls the turn back to its user message so the history stays valid and the next turn can run.
    /// </summary>
    private async Task<bool> RollBackToLatestUserMessageAsync(bool spill, CancellationToken ct)
    {
        var u = -1;
        for (var idx = _session.Messages.Count - 1; idx >= 0; idx--)
        {
            var m = _session.Messages[idx];
            if (m.Role == MessageRole.User
                && !ModeInstructions.IsStateNotice(m.Content)
                && !(m.Content?.StartsWith("[Conversation summary", StringComparison.Ordinal) ?? false))
            {
                u = idx;
                break;
            }
        }
        if (u < 0)
            return false;

        // Drop everything after the user message so no assistant tool call is left without its results.
        while (_session.Messages.Count > u + 1)
            _session.Messages.RemoveAt(_session.Messages.Count - 1);

        if (spill)
        {
            if (InputBudget.IsSpilled(_session.Messages[u].Content))
                return false;
            return await SpillOversizedUserMessagesAsync(ct, forceLatest: true);
        }

        _session.Messages.RemoveAt(u);
        Log.Warn($"[OMA_OVERFLOW] removed user message {u} that could not fit");
        return true;
    }

    private bool TryAbortIfStillOverflows()
    {
        var estimate = TokenEstimate.EstimatePayload(
            _checkpointer.BuildContextWindow(_session),
            _tools.BuildToolDefinitionsFor(_tools.All.Select(t => t.Name)),
            ActiveModel);

        if (estimate <= EffectiveContextSize)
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
            $"{EffectiveContextSize} tokens. " +
            (baseEstimate > EffectiveContextSize
                ? $"The base prompt (system + {_tools.All.Count} tool definitions) alone is ~{baseEstimate} tokens — " +
                  "larger than the configured context_size, so no conversation can fit. " +
                  "Raise context_size, or remove tool definitions to shrink the base prompt."
                : "The most recent turns are too large to summarise away. " +
                  "Trim the latest messages or raise context_size."));
        _output.WriteDebug($"[OMA_OVERFLOW] post-compaction still overflows — estimate={estimate} base={baseEstimate} contextSize={EffectiveContextSize}");
        return true;
    }

    private async Task RenderCheckpoint(CheckpointEntry entry, TimeSpan elapsed, string trigger)
    {
        BumpHistoryRevision();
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
            await _sink.OnCheckpointAsync(entry.MessagesCompressed, elapsed.TotalSeconds, report.CheckpointIndex, entry.Summary, trigger, report.MessagesKept, tokensAfter, entry.MergedPrevious == true);
            await EmitUsageAsync();
        }
    }

    /// <returns>True when the history was replaced by a compacted one.</returns>
    private async Task<bool> RunCompactionAsync(int promptTokens, string? customInstructions, CancellationToken ct, string reason)
    {
        // Compaction summarizes the window that is actually sent (latest checkpoint summary +
        // messages after its cutoff), so judge compactability on that window.
        if (!Compactor.HasCompactableContent(_checkpointer.BuildContextWindow(_session)))
        {
            _output.WriteDebug($"[Compact] Skipped ({reason}) — messages={_session.Messages.Count} lastPromptTokens={promptTokens}");
            if (reason == "manual")
                _output.WriteInfo("Nothing to compact — conversation too short or already compact.");
            return false;
        }

        _output.WriteDebug($"[Compact] Triggered ({reason}) — messages={_session.Messages.Count} lastPromptTokens={promptTokens}");
        _session.Meta.IsCompacting = true;
        _output.ShowWaitingIndicator("Compacting");
        if (_sink is not null)
            await _sink.OnCompactionStartedAsync(reason, promptTokens);
        CompactionReport report;
        // Checkpoints the compaction folds away (they are cleared below).
        var checkpointsFolded = _session.Checkpoints.Count;
        var replaced = false;
        try
        {
            SessionState compacted;
            (compacted, report) = await _compactor.CompactAsync(_session, customInstructions, ct);
            report = report with { Reason = reason };

            // Nothing was summarized: CompactAsync hands back the same session. Clearing and
            // re-adding from it would wipe the history.
            if (!ReferenceEquals(compacted, _session) && report.MessagesCompressed > 0)
            {
                // Archive what the compaction removes (every message not carried over, plus the
                // checkpoints it folds) before replacing the history; the session manager appends
                // it to the session's archive file before it rewrites the session file.
                var kept = new HashSet<Message>(compacted.Messages, ReferenceEqualityComparer.Instance);
                var removed = _session.Messages
                    .Select((m, idx) => new ArchivedMessage(idx, m))
                    .Where(a => !kept.Contains(a.Message))
                    .ToList();
                _session.PendingArchive.Add(new CompactionArchiveEntry
                {
                    ArchivedAt = DateTime.UtcNow,
                    Reason = reason,
                    TurnIndex = _session.TurnCount,
                    MessagesBefore = _session.Messages.Count,
                    MessagesAfter = compacted.Messages.Count,
                    Summary = report.SummaryText,
                    Messages = removed,
                    Checkpoints = _session.Checkpoints.ToList(),
                    ArtifactIds = SummarySafety.ArtifactIdsIn(removed.Select(a => a.Message)),
                });

                _session.Messages.Clear();
                foreach (var msg in compacted.Messages)
                    _session.AddMessage(msg);

                // The compacted history already contains everything the latest checkpoint
                // summary covered; the old checkpoints point at indexes into the discarded
                // message list — drop them, or BuildContextWindow would splice a stale bubble.
                _session.Checkpoints.Clear();
                _session.CheckpointCutoffIndex = 0;
                // History was rewritten: bump the revision so another process holding an
                // older copy (with the old checkpoints) does not merge them back.
                BumpHistoryRevision();
                replaced = true;
            }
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
        if (replaced)
            _output.WriteInfo("The original messages are kept in the session archive (/archive to list or export them).");
        _output.WriteDebug($"[Compact] Done — {_session.Messages.Count} messages remaining");

        if (_sink is not null)
            await _sink.OnCompactionAsync(report.MessagesCompressed, report.Duration.TotalSeconds, checkpointsFolded, report.SummaryText, reason,
                report.MessagesBefore, report.MessagesAfter, report.TokensBefore, report.TokensAfter, report.Chunks);

        await EmitUsageAsync();
        return replaced;
    }

    /// <summary>
    /// Marks a history rewrite (checkpoint added, compaction) with a revision bump so a
    /// cross-process refresh only adopts checkpoints from a strictly newer copy.
    /// </summary>
    private void BumpHistoryRevision()
    {
        if (_session.Settings is { } settings)
            settings.Commit();
        else
            _session.Meta.BumpRevision(_session.Meta.LastWriter ?? "loop");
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
            EffectiveContextSize,
            tracker.LastGenTokensPerSecond,
            tracker.AvgGenTokensPerSecond);
    }

    /// <summary>
    /// Turn-exit usage emission. Marks the turn as reported so the
    /// RunTurnInternalAsync finally-block can top-up exactly the turns that
    /// exit another way (abort, error) — every turn ends with terminal numbers.
    /// </summary>
    private bool _turnUsageReported;
    private double _serverTokenRatio = 1.0;

    private static int CalibrateEstimate(int localEstimate, double ratio)
        => (int)Math.Min(int.MaxValue, localEstimate * ratio);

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
        LlmClientFactory = () => _llm,
        EffectiveContext = _session.EffectiveContext,
    };

    /// <summary>Runs one tool call with the operator log around it: an [OMA_TOOLCALL] /
    /// [OMA_TOOLRESULT] pair per call (also for unknown, blocked, crashed and cancelled calls).
    /// The returned result is exactly what the guarded execution produced.</summary>
    private async Task<ToolResult> ExecuteGuardedAsync(ToolCall call, ITool? tool, ToolContext context, CancellationToken ct)
    {
        _toolLog.LogCall(call);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var result = await ExecuteGuardedCoreAsync(call, tool, context, ct);
            _toolLog.LogResult(call, result, System.Diagnostics.Stopwatch.GetElapsedTime(started));
            return result;
        }
        catch (OperationCanceledException)
        {
            _toolLog.LogResult(call, ToolResult.Error("Cancelled before the tool finished."), System.Diagnostics.Stopwatch.GetElapsedTime(started));
            throw;
        }
        catch (Exception ex)
        {
            _toolLog.LogResult(call, ToolResult.Crash($"{call.Name} crashed: {ex.Message}", ""), System.Diagnostics.Stopwatch.GetElapsedTime(started));
            throw;
        }
    }

    private async Task<ToolResult> ExecuteGuardedCoreAsync(ToolCall call, ITool? tool, ToolContext context, CancellationToken ct)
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

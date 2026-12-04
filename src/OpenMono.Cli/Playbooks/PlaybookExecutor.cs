using System.Text;
using System.Text.Json;
using OpenMono.Agents;
using OpenMono.Config;
using OpenMono.Hooks;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;
using OpenMono.Utils;

namespace OpenMono.Playbooks;

public sealed class PlaybookExecutor : IDisposable
{
    private readonly ILlmClient _llm;
    private readonly ToolRegistry _tools;
    private readonly IRenderer _renderer;
    private readonly AppConfig _config;
    private readonly PermissionEngine _permissions;
    private readonly ToolDispatcher _dispatcher;
    private readonly bool _ownsDispatcher;
    private readonly SessionState _session;

    private ContextUsageRecorder? _recorder;

    public PlaybookExecutor(
        ILlmClient llm,
        ToolRegistry tools,
        IRenderer renderer,
        AppConfig config,
        PermissionEngine permissions,
        SessionState? session = null,
        ToolDispatcher? dispatcher = null)
    {
        _llm = llm;
        _tools = tools;
        _renderer = renderer;
        _config = config;
        _permissions = permissions;

        _session = session ?? new SessionState();

        _ownsDispatcher = dispatcher is null;
        _dispatcher = dispatcher ?? new ToolDispatcher(
            tools,
            permissions,
            renderer,
            config,
            _session);
    }

    public void Dispose()
    {
        if (_ownsDispatcher)
            _dispatcher.Dispose();
    }

    public PlaybookToolPlan BuildToolPlan(PlaybookDefinition playbook)
    {
        var steps = ResolveStepOrder(playbook.Steps);
        var allToolsByName = new Dictionary<string, PlaybookPlanTool>(StringComparer.OrdinalIgnoreCase);

        var planSteps = steps.Select(s =>
        {
            var registry = BuildEffectiveToolRegistry(s, playbook);
            foreach (var tool in registry.All)
            {
                if (!allToolsByName.ContainsKey(tool.Name))
                {
                    allToolsByName[tool.Name] = new PlaybookPlanTool
                    {
                        Name = tool.Name,
                        IsReadOnly = tool.IsReadOnly,
                        Dangerous = IsDangerousTool(tool.Name),
                    };
                }
            }

            return new PlaybookPlanStep
            {
                Id = s.Id,
                Gate = s.Gate,
                Description = s.InlinePrompt is { Length: > 0 } p ? (p.Length > 120 ? p[..120] + "..." : p) : s.File,
            };
        }).ToList();

        var planTools = allToolsByName.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();

        return new PlaybookToolPlan
        {
            PlaybookName = playbook.Name,
            Steps = planSteps,
            Tools = planTools,
            RequiresModeSwitch = false,
        };
    }

    public async Task<string> ExecuteAsync(
        PlaybookDefinition playbook,
        Dictionary<string, object> parameters,
        PlaybookState? resumeFrom,
        string sessionId,
        CancellationToken ct)
    {
        return (await ExecuteDetailedAsync(playbook, parameters, resumeFrom, sessionId, ct)).Output;
    }

    /// <summary>
    /// Structured playbook result. <see cref="Abort"/> is non-null when the run did
    /// not complete: the output text starts with "Playbook '...' aborted" AND the
    /// abort carries a machine-readable <see cref="PlaybookAbortInfo.ErrorCode"/>
    /// so callers (and ACP <c>tool_end</c>) never have to parse prose.
    /// </summary>
    public sealed record PlaybookExecResult(string Output, PlaybookAbortInfo? Abort);

    public sealed record PlaybookAbortInfo(string ErrorCode, string StepId, string Detail);

    public static class PlaybookAbortCodes
    {
        public const string DoomLoopEscalated = "doom_loop_escalated";
        public const string GateRefused = "gate_refused";
        public const string ScriptFailed = "script_failed";
        public const string DependencyMissing = "dependency_missing";
        public const string ParameterError = "parameter_error";
        public const string StepFailed = "step_failed";
        /// <summary>A step burned its whole <c>max-tool-loops</c> budget (frontmatter,
        /// per-playbook) without finishing. Distinct from <see cref="StepFailed"/> so
        /// harnesses can tell "ran out of turns" from "a tool reported an error".</summary>
        public const string ToolLoopExhausted = "tool_loop_exhausted";
    }

    /// <summary>Marker embedded in the step error when the tool-loop budget is spent. The
    /// step-error → abort-code mapping below keys off this (it cannot carry a code directly
    /// because RunStepAsync only returns an error string).</summary>
    public const string ToolLoopExhaustedMarker = "maximum tool loop count";

    public async Task<PlaybookExecResult> ExecuteDetailedAsync(
        PlaybookDefinition playbook,
        Dictionary<string, object> parameters,
        PlaybookState? resumeFrom,
        string sessionId,
        CancellationToken ct)
    {

        var validationError = ParameterValidator.Validate(playbook, parameters);
        if (validationError is not null)
            return new PlaybookExecResult($"Parameter error: {validationError}",
                new PlaybookAbortInfo(PlaybookAbortCodes.ParameterError, "", validationError));

        // retry-count lives here: completed internal re-runs so far. Doom-loop AND
        // tool-loop-exhaustion aborts retry, and only when the playbook opts in
        // (retry-on-abort) and retry-count is under retry-attempt-limit. Zero model moves
        // happen between an abort and its re-run — the loop re-invokes the attempt directly
        // instead of yielding control to the model (a bare failure handed back to the model
        // gets re-implemented by hand outside the playbook — observed live).
        var limit = playbook.RetryOnAbort ? Math.Max(0, playbook.RetryAttemptLimit) : 0;
        var aborts = new List<PlaybookAbortRecord>();
        if (resumeFrom is not null)
            aborts.AddRange(resumeFrom.Aborts);

        for (var retryCount = 0; ; retryCount++)
        {
            // Fresh executor-driven attempt: lift any escalation barrier left by the previous
            // attempt's abort so the step loop's own tool calls flow. Model-driven calls made
            // outside an attempt stay blocked (the flag is only cleared here and on explicit
            // new invocations — never on continuations).
            _dispatcher.ClearEscalationAck();
            PlaybookState state;
            if (retryCount == 0)
            {
                state = resumeFrom ?? new PlaybookState
                {
                    PlaybookName = playbook.Name,
                    SessionId = sessionId,
                    Parameters = parameters,
                };
            }
            else
            {
                // Fresh non-resume run from step 1, carrying the abort history so it survives
                // in the state file (step checkpoints are NOT carried — the re-run is clean).
                state = new PlaybookState
                {
                    PlaybookName = playbook.Name,
                    SessionId = sessionId,
                    Parameters = parameters,
                };
                state.Aborts.AddRange(aborts);
            }

            var result = await RunAttemptAsync(playbook, state, sessionId, retryCount, limit, ct);

            if (result.Abort is null)
                return result;

            // Only budget aborts re-run: a doom loop (possibly a false positive) or a spent
            // tool-loop budget (a fresh attempt may sample differently). Anything else
            // (gate, script, dependency, parameter, step failure) hard-aborts immediately.
            var retryableAbort = result.Abort.ErrorCode is PlaybookAbortCodes.DoomLoopEscalated
                or PlaybookAbortCodes.ToolLoopExhausted;
            if (!retryableAbort || retryCount >= limit)
            {
                // Hard abort: non-retryable failures never retry, and a retryable abort at
                // retry-count == limit escalates to the caller (turn ends there).
                if (retryableAbort && playbook.RetryOnAbort)
                    return result with { Output = $"{result.Output}\n(retry-on-abort: {retryCount}/{limit} internal re-run(s) exhausted — escalating)" };
                return result;
            }

            var entry = new PlaybookAbortRecord(
                Step: result.Abort.StepId.Length > 0 ? result.Abort.StepId : null,
                Pattern: TruncateSignature(
                    !string.IsNullOrEmpty(_dispatcher.LastDoomPattern)
                        ? _dispatcher.LastDoomPattern
                        : _dispatcher.LastDoomSignature),
                Attempt: retryCount + 1,
                MaxAttempts: limit,
                At: DateTime.UtcNow.ToString("O"),
                Code: result.Abort.ErrorCode);
            aborts.Add(entry);
            state.Aborts.Add(entry);
            // Persist immediately: harnesses polling the state file forward each attempt
            // mid-run instead of only seeing the terminal abort.
            await state.SaveAsync(_config.DataDirectory, ct);
            _renderer.WriteWarning($"  Playbook '{playbook.Name}' aborted ({result.Abort.ErrorCode}) (attempt {retryCount + 1}/{limit}) — re-running from step 1 with no model input");
        }
    }

    /// <summary>Cap the recorded doom-loop pattern so a long repeating sequence still fits the
    /// downstream scan_errors.pattern column (server stores up to 1000). The pattern is a
    /// sequence of tool-call summaries, so a generous cap keeps the full "which calls cycled"
    /// while staying bounded.</summary>
    private static string TruncateSignature(string sig) =>
        string.IsNullOrEmpty(sig) ? "" : sig.Length > 1000 ? sig[..1000] : sig;

    /// <summary>One full playbook run, from step 1 (or a resume checkpoint) to completion or
    /// abort. Called once per attempt by <see cref="ExecuteDetailedAsync"/>.</summary>
    private async Task<PlaybookExecResult> RunAttemptAsync(
        PlaybookDefinition playbook,
        PlaybookState state,
        string sessionId,
        int retryCount,
        int limit,
        CancellationToken ct)
    {
        var plan = BuildToolPlan(playbook);
        var runId = state.SessionId;
        // Clean slate for the whole playbook run so a previous run's / step's tool calls
        // can never combine with this run's to form a phantom doom-loop cycle.
        _dispatcher.ResetDoomLoop($"playbook '{playbook.Name}' run {runId} start");
        _permissions.PushPlaybookScope(runId, plan.Tools.Select(t => t.Name));

        _recorder = new ContextUsageRecorder(playbook.Name, runId, _config.DataDirectory, active: playbook.ReportCtx);

        string? logPath = playbook.LogOutput ? BuildLogPath(_config.DataDirectory, playbook.Name, runId) : null;
        using var log = logPath is not null ? new StreamWriter(logPath, append: true) { AutoFlush = true } : null;

        try
        {
            var thinkLabel = playbook.Thinking is { Length: > 0 } t ? $" · thinking={t}" : "";
            var retryLabel = retryCount > 0 ? $" · retry {retryCount}/{limit}" : "";
            _renderer.WriteInfo($"Playbook: {playbook.Name} v{playbook.Version}{thinkLabel}{retryLabel}");
            if (logPath is not null)
            {
                log!.WriteLine($"=== Playbook '{playbook.Name}' v{playbook.Version} — run {runId} — started {DateTime.UtcNow:O} ===");
                _renderer.WriteInfo($"  Logging raw output to {logPath}");
            }

            var steps = ResolveStepOrder(playbook.Steps);
            var finalOutput = new StringBuilder();
            var totalSteps = steps.Count;
            var stepNumber = 0;

            foreach (var step in steps)
            {
                stepNumber++;

                if (state.IsStepCompleted(step.Id))
                {
                    _renderer.WriteInfo($"  Step '{step.Id}' — already completed (resumed)");
                    continue;
                }

                foreach (var dep in step.Requires)
                {
                    if (!state.IsStepCompleted(dep))
                        return new PlaybookExecResult($"Step '{step.Id}' requires '{dep}' which is not completed.",
                            new PlaybookAbortInfo(PlaybookAbortCodes.DependencyMissing, step.Id, dep));
                }

                state.CurrentStepId = step.Id;
                var progressLabel = $"Step {stepNumber}/{totalSteps}: {step.Id}";
                _renderer.ShowToolProgress(progressLabel);
                _renderer.WriteInfo($"  Step '{step.Id}' — running...");

                var stepContent = await GetStepContentAsync(step, playbook, state, ct);
                log?.WriteLine($"\n--- [{DateTime.UtcNow:O}] Step '{step.Id}' — prompt ---\n{stepContent}");

                if (step.Gate != GateType.None && playbook.SkipPermissions)
                {
                    _renderer.WriteInfo($"  Step '{step.Id}' — gate '{step.Gate}' auto-approved (skip-permissions)");
                }
                else if (step.Gate != GateType.None)
                {
                    if (IsNonInteractiveSession())
                    {
                        var msg = $"Playbook '{playbook.Name}' aborted: gate '{step.Id}' ({step.Gate}) requires interactive confirmation.";
                        _renderer.WriteWarning($"  {msg}");
                        return new PlaybookExecResult(msg,
                            new PlaybookAbortInfo(PlaybookAbortCodes.GateRefused, step.Id, step.Gate.ToString()));
                    }

                    var gateResult = await HandleGateAsync(step.Gate, step.Id, stepContent, ct);
                    if (!gateResult)
                    {
                        _renderer.WriteInfo($"  Step '{step.Id}' — skipped by user");
                        continue;
                    }
                }

                _recorder?.BeginStep(step.Id);
                var (output, stepError) = await RunStepAsync(step, stepContent, playbook, state, progressLabel, ct);
                if (stepError is not null)
                {
                    log?.WriteLine($"--- Step '{step.Id}' — ERROR ---\n{stepError}");
                    _renderer.WriteWarning($"  Step '{step.Id}' aborted — {stepError}");
                    _recorder?.CompleteStep(step.Id);
                    var code = stepError.Contains(ToolLoopExhaustedMarker, StringComparison.Ordinal)
                        ? PlaybookAbortCodes.ToolLoopExhausted
                        : stepError.Contains("doom loop", StringComparison.OrdinalIgnoreCase)
                            ? PlaybookAbortCodes.DoomLoopEscalated
                            : PlaybookAbortCodes.StepFailed;
                    return new PlaybookExecResult($"Playbook '{playbook.Name}' aborted at step '{step.Id}'.\n{stepError}",
                        new PlaybookAbortInfo(code, step.Id, stepError));
                }
                log?.WriteLine($"--- Step '{step.Id}' — output ---\n{output}");

                if (step.Script is not null)
                {
                    var scriptPath = Path.Combine(playbook.BasePath, step.Script);
                    if (File.Exists(scriptPath))
                    {
                        var (exit, stdout, stderr) = await Utils.ProcessRunner.RunAsync(
                            $"bash \"{scriptPath}\"", _config.WorkingDirectory, ct: ct);
                        if (exit != 0)
                        {
                            _renderer.WriteWarning($"  Step '{step.Id}' aborted — validation script failed:\n{stdout}{stderr}");
                            var detail = $"{stdout}{stderr}";
                            return new PlaybookExecResult($"Playbook '{playbook.Name}' aborted at step '{step.Id}'.\n{stdout}{stderr}",
                                new PlaybookAbortInfo(PlaybookAbortCodes.ScriptFailed, step.Id, detail));
                        }
                    }
                }

                state.CompleteStep(step.Id, output, step.Output);
                _renderer.WriteInfo($"  Step '{step.Id}' — done");
                _recorder?.CompleteStep(step.Id);

                await state.SaveAsync(_config.DataDirectory, ct);

                if (step == steps[^1])
                    finalOutput.Append(output);
            }

            _renderer.WriteInfo($"Playbook '{playbook.Name}' completed ({state.CompletedSteps.Count} steps)");
            log?.WriteLine($"=== Playbook '{playbook.Name}' completed {DateTime.UtcNow:O} ({state.CompletedSteps.Count} steps) ===");
            if (_recorder is not null) _recorder.Aborted = false;
            return new PlaybookExecResult(finalOutput.Length > 0 ? finalOutput.ToString() : "Playbook completed.", Abort: null);
        }
        finally
        {
            _renderer.ClearToolProgress();

            // Flush ctx-usage on EVERY exit path — normal completion, a step abort (doom loop,
            // gate, script failure), or an exception. An aborted run still consumed context and
            // must be reported so slot sizing reflects real usage.
            _recorder?.Flush(_config.DataDirectory);

            try
            {
                _permissions.PopPlaybookScope(runId);
            }
            catch (InvalidOperationException ex)
            {
                _renderer.WriteWarning($"PopPlaybookScope failed — scope stack corrupted: {ex.Message}");
            }
        }
    }

    private static string BuildLogPath(string dataDirectory, string playbookName, string runId)
    {
        var dir = Path.Combine(dataDirectory, "playbook-logs");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"{playbookName}_{runId}.log");
    }

    private async Task<string> GetStepContentAsync(
        StepDefinition step, PlaybookDefinition playbook, PlaybookState state, CancellationToken ct)
    {
        string raw;

        if (step.File is not null)
        {
            var filePath = Path.Combine(playbook.BasePath, step.File);
            raw = File.Exists(filePath) ? await File.ReadAllTextAsync(filePath, ct) : step.InlinePrompt ?? "";
        }
        else
        {
            raw = step.InlinePrompt ?? $"Execute step '{step.Id}' of the {playbook.Name} playbook.";
        }

        return await TemplateEngine.ResolveAsync(raw, state, playbook, _config.WorkingDirectory, ct);
    }

    private async Task<bool> HandleGateAsync(GateType gate, string stepId, string content, CancellationToken ct)
    {
        var preview = content.Length > 500 ? content[..500] + "..." : content;

        return gate switch
        {
            GateType.Confirm => (await _renderer.AskUserAsync(
                $"Step '{stepId}' ready. Proceed? [y/N]", ct))
                .Equals("y", StringComparison.OrdinalIgnoreCase),

            GateType.Review => (await _renderer.AskUserAsync(
                $"Step '{stepId}' preview:\n{preview}\n\nProceed? [y/N]", ct))
                .Equals("y", StringComparison.OrdinalIgnoreCase),

            GateType.Approve => (await _renderer.AskUserAsync(
                $"Step '{stepId}' requires approval:\n{preview}\n\nApprove? [y/N]", ct))
                .Equals("y", StringComparison.OrdinalIgnoreCase),

            _ => true,
        };
    }

    private async Task<(string Output, string? Error)> RunStepAsync(
        StepDefinition step, string content, PlaybookDefinition playbook, PlaybookState state, string progressLabel, CancellationToken ct)
    {
        var messages = new List<Message>
        {
            new()
            {
                Role = MessageRole.System,
                Content = playbook.RoleDescription ?? "You are a coding assistant executing a playbook step."
            },
            new() { Role = MessageRole.User, Content = content }
        };

        var effectiveTools = BuildEffectiveToolRegistry(step, playbook);

        var toolDefs = effectiveTools.BuildToolDefinitions();

        JsonElement? outputSchema = null;
        if (step.OutputSchema is not null)
        {
            var schemaPath = Path.Combine(playbook.BasePath, step.OutputSchema);
            if (File.Exists(schemaPath))
            {
                using var schemaDoc = JsonDocument.Parse(await File.ReadAllTextAsync(schemaPath, ct));
                outputSchema = schemaDoc.RootElement.Clone();

                // llama.cpp's json_schema-to-grammar converter needs a typed `properties` entry for every
                // `required` field to build a real constraint — `required` alone degrades to a near-unconstrained
                // grammar, so the model outputs whatever shape it thinks fits and validation just keeps failing.
                if (outputSchema.Value.TryGetProperty("required", out var requiredEl) &&
                    requiredEl.ValueKind == JsonValueKind.Array)
                {
                    var hasProperties = outputSchema.Value.TryGetProperty("properties", out var propsEl) &&
                        propsEl.ValueKind == JsonValueKind.Object;
                    var missingFromProperties = requiredEl.EnumerateArray()
                        .Select(e => e.GetString())
                        .Where(name => !string.IsNullOrEmpty(name) && (!hasProperties || !propsEl.TryGetProperty(name!, out _)))
                        .ToList();

                    if (missingFromProperties.Count > 0)
                    {
                        _renderer.WriteWarning(
                            $"Step '{step.Id}' output-schema '{step.OutputSchema}' lists required field(s) " +
                            $"({string.Join(", ", missingFromProperties)}) with no matching typed entry in 'properties' — " +
                            "grammar-constrained decoding will be effectively unconstrained on llama.cpp. Add a " +
                            "'properties' entry (with a type) for every required field.");
                    }
                }
            }
            else
            {
                _renderer.WriteWarning(
                    $"Step '{step.Id}' declares output-schema '{step.OutputSchema}' but the file was not found — JSON is not enforced.");
            }
        }

        // Thinking resolution: playbook `thinking:` frontmatter, default off (matches the
        // interactive session default). The flag is always resolved to an explicit level for
        // reasoning models so llama.cpp never falls back to the chat template's own default,
        // and the thinking sampler overrides (ThinkingTemperature/TopP) apply exactly when
        // thinking is on — thinking models degenerate at low temperature.
        var profile = OpenMono.Llm.ReasoningResolver.Profile(_config, _config.Llm.Endpoint, _config.Llm.Model);
        var thinkLevel = playbook.Thinking;
        if (thinkLevel is not null && thinkLevel != "off")
        {
            if (profile.Kind == ReasoningKind.None)
            {
                _renderer.WriteWarning($"Playbook '{playbook.Name}' declares 'thinking: {thinkLevel}' but model '{_config.Llm.Model}' has no reasoning support — ignored.");
                thinkLevel = null;
            }
            else if (profile.Kind == ReasoningKind.EffortLevels
                     && !profile.Levels.Contains(thinkLevel, StringComparer.OrdinalIgnoreCase))
            {
                var levels = string.Join(", ", profile.Levels);
                thinkLevel = ModelReasoningProfile.NearestLevel(thinkLevel, profile.Levels, profile.DefaultLevel);
                _renderer.WriteWarning($"Playbook '{playbook.Name}' declares unknown 'thinking: {thinkLevel}' for model '{_config.Llm.Model}' (server reports: {levels}) — using '{thinkLevel}'.");
            }
        }
        var thinkingEnabled = profile.Kind != ReasoningKind.None && thinkLevel is not null && thinkLevel != "off";
        var effort = ModelReasoningProfile.SelectRequestEffort(profile, _config.Llm.ReasoningEffort, thinkLevel, thinkingEnabled);
        var requestEffort = effort.Effort;
        var enableThinking = thinkingEnabled || ModelReasoningProfile.IsActiveEffort(requestEffort);
        var options = new LlmOptions
        {
            Model = _config.Llm.Model,
            Temperature = thinkingEnabled && profile.ThinkingTemperature is { } tt ? tt : (playbook.Temperature ?? _config.Llm.Temperature),
            TopP = thinkingEnabled && profile.ThinkingTopP is { } ttp ? ttp : _config.Llm.TopP,
            MaxTokens = _config.Llm.MaxOutputTokens,
            EnableThinking = profile.Kind == ReasoningKind.None && !ModelReasoningProfile.IsActiveEffort(requestEffort)
                ? null
                : enableThinking,
            ReasoningEffort = requestEffort,
            ReasoningEffortVerified = effort.Verified,
            PreserveThinking = profile.PreserveThinking && thinkingEnabled,
        };

        var result = new StringBuilder();
        var lastTurnText = "";
        var maxToolLoops = playbook.MaxToolLoops;
        var toolLoopCount = 0;

        // A playbook step is a fresh task — clear signature history AND the escalation
        // streak so the counter starts clean for this step's tool calls.
        _dispatcher.ResetDoomLoop($"playbook '{playbook.Name}' step '{step.Id}' start");

        while (toolLoopCount < maxToolLoops)
        {
            var pendingToolCalls = new List<ToolCall>();
            var textContent = new StringBuilder();
            var receivedFirstChunk = false;
            var thinkingStarted = false;
            var thinkingCollapsed = false;
            var thinkingChars = 0;

            int usagePrompt = 0, usageCompletion = 0, usageCached = 0;

            var indicatorShown = false;
            using var indicatorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var indicatorTask = Task.Delay(500, indicatorCts.Token).ContinueWith(t =>
            {
                if (!t.IsCanceled) { _renderer.ShowWaitingIndicator(); indicatorShown = true; }
            }, TaskScheduler.Default);

            try
            {
                await foreach (var chunk in _llm.StreamChatAsync(messages, toolDefs, options, ct))
                {
                    if (!indicatorCts.IsCancellationRequested)
                    {
                        indicatorCts.Cancel();
                        if (indicatorShown) _renderer.ClearWaitingIndicator();
                    }

                    if (chunk.ThinkingDelta is not null)
                    {
                        _renderer.AppendThinking(chunk.ThinkingDelta);
                        thinkingStarted = true;
                        thinkingChars += chunk.ThinkingDelta.Length;
                        continue;
                    }

                    if (!receivedFirstChunk)
                    {
                        if (thinkingStarted && !thinkingCollapsed)
                        {
                            _renderer.CollapseThinking(thinkingChars);
                            thinkingCollapsed = true;
                        }
                        _renderer.StartAssistantResponse();
                        receivedFirstChunk = true;
                    }

                    if (chunk.TextDelta is not null)
                    {
                        textContent.Append(chunk.TextDelta);
                        _renderer.StreamText(chunk.TextDelta);
                    }

                    if (chunk.ToolCallDelta is not null)
                    {
                        var tc = chunk.ToolCallDelta;
                        if (!pendingToolCalls.Any(t => t.Id == tc.Id))
                            pendingToolCalls.Add(tc);
                    }

                    if (chunk.Usage is not null)
                    {
                        // Same providers split usage across two stream events (prompt at start, completion at
                        // end). Accumulate across the whole request stream and record once below.
                        usagePrompt += chunk.Usage.PromptTokens;
                        usageCompletion += chunk.Usage.CompletionTokens;
                        usageCached += chunk.Usage.CachedTokens;
                    }

                    if (chunk.IsComplete) break;
                }
            }
            finally
            {
                if (!indicatorCts.IsCancellationRequested)
                    indicatorCts.Cancel();
                await indicatorTask;
                _renderer.ClearWaitingIndicator();
            }

            if (thinkingStarted && !thinkingCollapsed)
                _renderer.CollapseThinking(thinkingChars);

            _renderer.EndAssistantResponse();
            _renderer.ShowToolProgress(progressLabel);
            result.Append(textContent);
            lastTurnText = textContent.ToString();

            _recorder?.Record(step.Id, ContextCallSource.Step, usagePrompt, usageCompletion, usageCached,
                pendingToolCalls.Select(ToContextToolCall));

            if (pendingToolCalls.Count == 0)
                break;

            toolLoopCount++;

            messages.Add(new Message
            {
                Role = MessageRole.Assistant,
                Content = textContent.ToString(),
                ToolCalls = pendingToolCalls
            });

            // HARD BLOCK: reject any tool calls outside the effective allowlist
            var disallowedCalls = pendingToolCalls
                .Where(call => !(_tools.Resolve(call.Name) is { } && effectiveTools.All.Any(t => t.Name.Equals(call.Name, StringComparison.OrdinalIgnoreCase))))
                .ToList();

            if (disallowedCalls.Count > 0)
            {
                var allowedToolNames = string.Join(", ", effectiveTools.All.Select(t => t.Name).OrderBy(n => n));
                var disallowedNames = string.Join(", ", disallowedCalls.Select(c => c.Name));
                var errorMsg = $"Tool call(s) not allowed in playbook '{playbook.Name}': {disallowedNames}. " +
                               $"Allowed tools: {allowedToolNames}. Do not retry this tool.";

                // Replace disallowed calls with error results
                var resultMap = new Dictionary<string, ToolResult>();
                foreach (var call in disallowedCalls)
                {
                    resultMap[call.Id] = ToolResult.Error(errorMsg);
                }

                // Execute only the allowed calls
                var allowedCalls = pendingToolCalls.Where(c => !disallowedCalls.Any(dc => dc.Id == c.Id)).ToList();
                var allowedResults = await _dispatcher.ExecuteToolCallsAsync(allowedCalls, ct);
                var allowedIdx = 0;
                foreach (var call in allowedCalls)
                {
                    resultMap[call.Id] = allowedIdx < allowedResults.Length
                        ? allowedResults[allowedIdx++]
                        : allowedResults.Length > 0
                            ? allowedResults[0]
                            : ToolResult.Error("Tool execution produced no result.");
                }

                for (var i = 0; i < pendingToolCalls.Count; i++)
                {
                    var call = pendingToolCalls[i];
                    var toolResult = resultMap[call.Id];
                    messages.Add(new Message
                    {
                        Role = MessageRole.Tool,
                        Content = toolResult.ContentForModel,
                        ToolCallId = call.Id
                    });
                    result.AppendLine($"\n[Tool: {call.Name}]\n{toolResult.Content}");
                }
            }
            else
            {
                var toolResults = await _dispatcher.ExecuteToolCallsAsync(pendingToolCalls, ct);

                for (var i = 0; i < pendingToolCalls.Count; i++)
                {
                    var call = pendingToolCalls[i];
                    // Defensive: the dispatcher contract is one result per call, but never let
                    // a short array throw IndexOutOfRange — fall back to the first result
                    // (doom-loop guards historically returned a single shared result).
                    var toolResult = i < toolResults.Length
                        ? toolResults[i]
                        : toolResults.Length > 0
                            ? toolResults[0]
                            : ToolResult.Error("Tool execution produced no result.");

                    messages.Add(new Message
                    {
                        Role = MessageRole.Tool,
                        Content = toolResult.ContentForModel,
                        ToolCallId = call.Id
                    });

                    result.AppendLine($"\n[Tool: {call.Name}]\n{toolResult.Content}");

                    // Tier-3 doom-loop: the agent is stuck repeating identical calls. Bail out of
                    // the tool loop so the step can be aborted and surfaced to the user instead of
                    // burning the remaining tool-loop budget on the same failing call.
                    if (toolResult.EscalatedToUser)
                    {
                        var msg = $"step '{step.Id}' hit a doom loop (same tool calls repeated 5+ times) — escalated to the user";
                        _renderer.WriteWarning($"  {msg}");
                        return (result.ToString(), msg);
                    }
                }
            }
        }

        // The tool-loop budget (max-tool-loops, per-playbook frontmatter) is spent: this is an
        // ABORT, not a shrug. Previously this fell through with a null error and the step
        // continued to schema enforcement as if it had finished — a run that never completed
        // could look healthy. The marker maps to PlaybookAbortCodes.ToolLoopExhausted above,
        // which ends the turn via BreakTurn (never retried: only doom aborts re-run).
        if (toolLoopCount >= maxToolLoops)
        {
            var msg = $"step '{step.Id}' reached maximum tool loop count ({maxToolLoops}) — aborting";
            _renderer.WriteWarning($"  {msg}");
            return (result.ToString(), msg);
        }

        if (outputSchema is { } schema)
            return await EnforceJsonOutputAsync(schema, messages, options, lastTurnText, step.Id, ct);

        return (result.ToString(), null);
    }

    /// <summary>Validates the step's final text against its output-schema; on mismatch, re-prompts the
    /// LLM for a correction — with no tools offered and the schema sent as a grammar-constrained
    /// response_format, so on llama.cpp/OpenAI-compat providers this correction is itself guaranteed
    /// to come back valid (at most one retry ever needed there). Providers that ignore response_format
    /// (e.g. Anthropic) fall back to prompt-based correction for up to 3 attempts.</summary>
    private async Task<(string Output, string? Error)> EnforceJsonOutputAsync(
        JsonElement schema,
        List<Message> messages,
        LlmOptions options,
        string candidate,
        string stepId,
        CancellationToken ct)
    {
        const int maxRetries = 3;
        var correctionOptions = options with { ResponseFormatSchema = schema };

        for (var attempt = 0; ; attempt++)
        {
            string? problem = TryExtractJson(candidate, out var json)
                ? FindMissingRequiredFields(json, schema)
                : "the response was not valid JSON";

            if (problem is null)
                return (json, null);

            if (attempt >= maxRetries)
                return (candidate, $"step '{stepId}' did not produce JSON matching its output-schema after {maxRetries} retries ({problem})");

            _renderer.WriteWarning($"  Step '{stepId}' — JSON attempt {attempt + 1} rejected: {problem}. Retrying.");

            messages.Add(new Message { Role = MessageRole.Assistant, Content = candidate });
            messages.Add(new Message
            {
                Role = MessageRole.User,
                Content = $"Your response did not satisfy the required JSON schema: {problem}. " +
                          "Return ONLY the corrected JSON — no prose, no markdown code fences, no tool calls.",
            });

            var retryText = new StringBuilder();
            int usagePrompt = 0, usageCompletion = 0, usageCached = 0;
            await foreach (var chunk in _llm.StreamChatAsync(messages, tools: null, correctionOptions, ct))
            {
                if (chunk.TextDelta is not null)
                {
                    retryText.Append(chunk.TextDelta);
                    _renderer.StreamText(chunk.TextDelta);
                }
                if (chunk.Usage is not null)
                {
                    usagePrompt += chunk.Usage.PromptTokens;
                    usageCompletion += chunk.Usage.CompletionTokens;
                    usageCached += chunk.Usage.CachedTokens;
                }
                if (chunk.IsComplete) break;
            }
            _recorder?.Record(stepId, ContextCallSource.JsonCorrection, usagePrompt, usageCompletion, usageCached);
            _renderer.EndAssistantResponse();
            candidate = retryText.ToString();
        }
    }

    /// <summary>Summarise a tool invocation into a short name + command label for context-usage
    /// reporting. For Bash the <c>command</c> argument is surfaced directly; other tools fall back
    /// to the arg that names the thing they acted on, else the raw arguments. Fail-open: bad
    /// arguments never break the recorder.</summary>
    private static ContextToolCall ToContextToolCall(ToolCall call)
    {
        var command = call.Arguments;
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "command", "file_path", "script", "url", "path" })
                {
                    if (root.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                    {
                        command = el.GetString()!;
                        break;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // fall through and keep raw arguments
        }
        return new ContextToolCall { Name = call.Name, Command = command };
    }

    /// <summary>Strips a markdown code fence if present, then narrows to the outermost {..}/[..] span.
    /// Models routinely wrap JSON in prose or fences even when asked not to.</summary>
    private static bool TryExtractJson(string text, out string json)
    {
        var trimmed = text.Trim();

        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = trimmed.IndexOf('\n');
            var closingFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline > 0 && closingFence > firstNewline)
                trimmed = trimmed[(firstNewline + 1)..closingFence].Trim();
        }

        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '['))
        {
            var start = trimmed.IndexOfAny(['{', '[']);
            if (start < 0) { json = ""; return false; }
            var closeChar = trimmed[start] == '{' ? '}' : ']';
            var end = trimmed.LastIndexOf(closeChar);
            if (end <= start) { json = ""; return false; }
            trimmed = trimmed[start..(end + 1)];
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            json = trimmed;
            return true;
        }
        catch (JsonException)
        {
            json = "";
            return false;
        }
    }

    private static string? FindMissingRequiredFields(string json, JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("required", out var requiredEl) ||
            requiredEl.ValueKind != JsonValueKind.Array)
            return null;

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return "expected a JSON object at the top level";

        var missing = requiredEl.EnumerateArray()
            .Select(e => e.GetString())
            .Where(name => !string.IsNullOrEmpty(name) && !doc.RootElement.TryGetProperty(name!, out _))
            .ToList();

        return missing.Count > 0 ? $"missing required field(s): {string.Join(", ", missing)}" : null;
    }

    private ToolRegistry BuildEffectiveToolRegistry(StepDefinition step, PlaybookDefinition playbook)
    {
        var filtered = new ToolRegistry();

        var agentAllowedTools = step.Agent is not null && BuiltInAgents.All.TryGetValue(step.Agent, out var agentDef)
            ? agentDef.AllowedTools
            : null;

        foreach (var tool in _tools.All)
        {
            var passesPlaybook = ToolNameMatcher.IsAllowed(tool.Name, playbook.AllowedTools);
            var passesAgent = agentAllowedTools is null || ToolNameMatcher.IsAllowed(tool.Name, agentAllowedTools);

            if (passesPlaybook && passesAgent)
                filtered.Register(tool);
        }

        return filtered;
    }

    private static bool IsDangerousTool(string toolName) => toolName switch
    {
        "Bash" => true,
        "FileWrite" => true,
        "FileEdit" => true,
        "ApplyPatch" => true,
        _ => false,
    };

    private static bool IsNonInteractiveSession() =>
        Console.IsInputRedirected || Console.IsOutputRedirected;

    private static List<StepDefinition> ResolveStepOrder(StepDefinition[] steps)
    {
        var ordered = new List<StepDefinition>();
        var visited = new HashSet<string>();

        void Visit(StepDefinition step)
        {
            if (visited.Contains(step.Id)) return;
            visited.Add(step.Id);

            foreach (var dep in step.Requires)
            {
                var depStep = steps.FirstOrDefault(s => s.Id == dep);
                if (depStep is not null) Visit(depStep);
            }

            ordered.Add(step);
        }

        foreach (var step in steps) Visit(step);
        return ordered;
    }
}

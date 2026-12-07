# Context size, compaction and checkpointing across models and backends — implementation plan

Status: plan for OMA to implement. Written Nov 24, 2026 from a read-only review of this clone.
Companion report (PDF/Page): "OMA context size, compaction and checkpointing across model and backend switches".

Line references are to the working tree of `release11022026` at `a7a5fae` **including the uncommitted work
present on Nov 24** (marked WT), unless marked **IMP**, which means branch
`agent/oma-improvements-20261117` at `36f7f3d`. Line numbers will drift; search for the quoted symbol if a
line has moved.

---

## 0. Before you start (merge order and a known compile clash)

1. **Land `agent/oma-improvements-20261117` first.** It contains the base this plan builds on:
   - `1552484` ContextSizeDetector (`src/OpenMono.Cli/Llm/ContextSizeDetector.cs`), `ContextSizeResolver.Resolve/ApplyDetection`,
     `ContextSizeSource` (`src/OpenMono.Core/Config/AppConfig.cs`), and `Func<int>` providers in
     `Compactor`/`Checkpointer`.
   - `36676b6` artifacts with head+tail preview and the `ReadOutput` tool.
   - `eca5a6c` llama.cpp compose knobs (`scripts/lib/llama-compose.sh`).
   - `70087ec` stable system prompt and tool list (prompt-cache friendly).
2. **Compile clash with the uncommitted work.** The WT calls
   `ContextSizeResolver.ResolveContextSize(...)` in
   `src/OpenMono.Cli/Commands/ModelCommand.cs:146` and `src/OpenMono.Cli/Acp/AcpEndpoints.cs:1176`.
   IMP removes `ResolveContextSize` (replaced by `Resolve(serverCtx, explicit, configured)` and
   `ApplyDetection`). After merging, these two call sites will not compile. Resolve them by moving to the
   per-session pipeline in WI-1/WI-2 below, not by re-adding `ResolveContextSize`.
3. The WT also adds `SessionSettings`, `SessionMetaMerger`, `ReasoningCapabilityCache` (untracked files).
   This plan builds on those; keep them.

---

## 1. Goal

Every LLM request the agent makes (main turn, checkpoint/compaction summary, sub-agent, playbook step) must
use a context budget that matches **the server actually serving that request**, for all three backends
(stock llama.cpp, Bonsai on the Prism llama.cpp fork, Strata), and must stay correct across `/model`,
`/models`, the ACP backend switch, sub-agents, playbooks and resume. Compaction and checkpointing must never
lose history silently and must succeed when the window shrinks.

---

## 2. Current behavior (short)

### 2.1 Where the context size comes from
- `LlmConfig.ContextSize` default `196608` (`src/OpenMono.Core/Config/AppConfig.cs:97`).
- `ConfigLoader.Load`: settings → `inference.ctx_size` (only if not explicit) → `OPENMONO_CONTEXT_SIZE`
  (`ConfigLoader.cs:58-67, 271-276`). An active model preset `MergeFrom` copies the preset's default
  `ContextSize=196608` and default `Endpoint` (`ConfigLoader.cs:218-223`, `AppConfig.cs:114-127`).
- Startup probe of the **default endpoint only**: `/props default_generation_settings.n_ctx`, then
  top-level `n_ctx`, then `/slots` (`src/OpenMono.Cli/Program.cs:1170-1252`). Server wins over explicit
  config. If nothing answers, the configured value (possibly the 196608 default) is used silently.
  IMP replaces this with `ContextSizeDetector` and refuses turns when unknown
  (IMP `ContextSizeResolver.cs:28-66`, IMP `ConversationLoop.cs:357-383`), still default endpoint only.
- Result: **one process-global number** `config.Llm.ContextSize`.

### 2.2 Who reads it
- TUI: `new Checkpointer(routingLlm, config.Llm.ContextSize)` and `new Compactor(...)` capture an **int**
  at startup (`Program.cs:553, 575`). IMP changes this to `() => config.Llm.ContextSize` (IMP
  `Program.cs:544, 566`).
- ACP: `ConversationLoopFactory.Create` builds a new loop per turn; the loop's default compactor and
  checkpointer read `config.Llm.ContextSize` at construction (`ConversationLoop.cs:112-113`).
- Gauge: `AnsiPainter.cs:850, 1860, 1931`, `LocalToolExecutor.cs:452`, `ConversationLoop.cs:1237-1247`,
  HostBridge writes the global from usage events (`src/OpenMono.HostBridge/TuiFrontend.cs:121`).

### 2.3 Switching
- `/model` (WT): re-probes `/props` of the active backend's endpoint **with the default API key**
  (`ModelCommand.cs:133-140`) and writes the global ctx unless explicit (`ModelCommand.cs:144-146`).
- `/models` backend switch (TUI): sets `ActiveBackend` and `Model` only; no ctx, reasoning or thinking
  re-probe (`ModelsCommand.cs:260-261`).
- ACP `POST /api/v1/sessions/{id}/backend` (WT): probes the new backend with its key, clamps thinking, then
  **writes the process-global** ctx (`AcpEndpoints.cs:1164-1176`), which affects every other ACP session.
- Sampling/reasoning profile for the main loop uses startup server info
  (`ConversationLoop.cs:404` `_config.Llm.ServerReasoning`); ACP capability cache keyed by the default
  endpoint (`AcpSessionStore.cs:49`); `AcpTurnRunner.cs:54-58, 1031` use `Config.Llm.Model/ServerReasoning`.
- Request routing: TUI uses `RoutingLlmClient` (session backend + model, `RoutingLlmClient.cs:55-82`);
  ACP uses `LlmClientPool` per session (`AcpTurnRunner.cs:93-112`).

### 2.4 Checkpointing (`src/OpenMono.Cli/Session/Checkpointer.cs`)
- Trigger: estimate > 65% of ctx and at least 2% foldable (`:12, :36, :43`), pre-turn and mid-turn
  (`ConversationLoop.cs:362-393, 445-478`).
- Summarizes only messages from the previous cutoff to the new cutoff, keeping 4 user turns (`:77-84`).
- Window = system + **latest** summary + ack + messages after cutoff (`:101-127`). Older summaries are not
  injected and not fed into the new summary → history from checkpoint N-1 is lost at checkpoint N.
- Summary call: `MaxTokens=4096, Temperature=0.1, EnableThinking=false` (`:142`).
- Persisted to `sessions/<date>_<id>.checkpoints.json` only when `Count > 0` (`SessionManager.cs:35-40`);
  `CheckpointEntry` has no model, backend or ctx (`src/OpenMono.Core/Session/CheckpointEntry.cs`).

### 2.5 Compaction (`src/OpenMono.Cli/Session/Compactor.cs`)
- Trigger: estimate > 80% (`:34`) when no checkpoint fired (`ConversationLoop.cs:394-400`), on overflow
  (one retry per turn, `ConversationLoop.cs:695-704`) and `/compact` (`:1106-1111`).
- Summarizes **all raw non-system messages** except the last 4 turns (`:54-59`), including those already
  behind a checkpoint; tool outputs > 2000 chars replaced by a placeholder without the artifact id
  (`SummarySafety.cs:8-35`). Throws `ContextOverflowException` if the summary prompt > 80% of ctx
  (`SummarySafety.cs:37-46`). Clears checkpoints in memory (`ConversationLoop.cs:1196-1202`) but the
  `.checkpoints.json` file is not deleted; ACP reload re-adopts it (`AcpSessionStore.cs:211-216`).

### 2.6 Estimates and overflow detection
- `TokenEstimate.Estimate = json.Length / 4` including tool definitions (`src/OpenMono.Cli/Utils/TokenEstimate.cs:10`);
  images serialized as a placeholder (`:61`). A second estimator `TokenEstimator` counts raw chars/4
  (`src/OpenMono.Cli/Session/TokenEstimator.cs:10`).
- Thresholds do not reserve output tokens; `MaxOutputTokens` default 16384 (`AppConfig.cs:98`).
- `OpenAiCompatClient` only checks HTTP 500/413 bodies for overflow (`OpenAiCompatClient.cs:135-143`);
  other 4xx go to `EnsureSuccessStatusCode` and are retried up to `MaxRetries=3` (`:15, :178`).

### 2.7 Sub-agents and playbooks
- `AgentTool` always builds `new OpenAiCompatClient(context.Config.Llm)` — default endpoint, default key,
  default model — and a child loop with the global ctx (`src/OpenMono.Cli/Tools/AgentTool.cs:128-142`).
- One process-wide `PlaybookExecutor(llm, ...)` with the default client (`Program.cs:393`); step requests
  set `Model = _config.Llm.Model` (`PlaybookExecutor.cs:519`); reasoning profile by model name only
  (`:500`); no compaction, checkpointing or overflow handling inside steps.

---

## 3. Backends in scope

| | Stock llama.cpp | Bonsai (Prism llama.cpp fork) | Strata |
|---|---|---|---|
| Launch | `llama-server` compose service, `ghcr.io/ggml-org/llama.cpp:server-*-b12110` (scripts/install.sh:909-912, 1042, 1137; versions.json) | Same service/port/flags, image `startuphakk/prism-llama.cpp_cuda` / `_vulkan` at `:latest` (scripts/lib/prism.sh:27-28, install.sh:913-915, 1043-1045). macOS builds the fork from `prism-b10772-e8fd209` (prism.sh:162). No Dockerfile in the repo | Host-native; `strata.sh` passes `--context`/`--parallel` (scripts/strata.sh:606-611) |
| Ctx reported by | `/props` `default_generation_settings.n_ctx` (per slot), `/slots[].n_ctx` | Presumably same as its upstream base — **verify** | `/health` `max_context` (public), `/props`, `/slots`, `/v1/status` behind bearer (docs/STRATA.md:101-103) — **verify which `/props` field** |
| Slots | `--ctx-size` divided by `--parallel N` unless `--kv-unified` | Same as base; `--kv-unified` may be missing on an old fork | Slots do **not** divide the context; each slot has full-context K/V (docs/STRATA.md:110-122) |
| Server-side cache | IMP opt-in `--cache-ram`, `--ctx-checkpoints`, `--checkpoint-min-step`, `--spec-type`, `--kv-unified` | Same knobs emitted unguarded by IMP; `--spec-type` requires b11723+ (IMP llama-compose.sh:23-27, 117-126) | Per-slot K/V session; prefix-cache behavior undocumented |

The agent currently has no notion of backend kind; Bonsai and stock llama.cpp are indistinguishable.

---

## 4. Bugs

| # | Sev | Bug | Where |
|---|---|---|---|
| B1 | High | Context size is process-global; ACP switches overwrite it for all sessions | AppConfig.cs:97; AcpEndpoints.cs:1175-1176; TuiFrontend.cs:121 |
| B2 | High | TUI thresholds frozen at startup (int snapshot) | Program.cs:553, 575 (IMP fixes freeze, still global) |
| B3 | High | TUI `/models` switch re-probes nothing | ModelsCommand.cs:260-261 |
| B4 | High | Sub-agents use default endpoint/model/key and global ctx | AgentTool.cs:128-142 |
| B5 | High | Playbooks pinned to default client/model; no ctx management in steps | Program.cs:393; PlaybookExecutor.cs:500, 519 |
| B6 | High | Checkpoint chain loses history | Checkpointer.cs:77-84, 101-127 |
| B7 | Med | Compaction summarizes raw history; throws when it doesn't fit | Compactor.cs:54-59, 154; SummarySafety.cs:37-46 |
| B8 | Med | Overflow on HTTP 400 not detected; 4xx retried | OpenAiCompatClient.cs:135-143, 178 |
| B9 | Med | `/model` probes non-default backend with default key | ModelCommand.cs:133-140 |
| B10 | Med | Reasoning/sampling profile from startup server; ACP capability cache keyed by default endpoint | ConversationLoop.cs:404; AcpSessionStore.cs:49; AcpTurnRunner.cs:54-58, 1031 |
| B11 | Med | Stale `.checkpoints.json` survives compaction and is restored/merged | SessionManager.cs:35-40, 139-150; AcpSessionStore.cs:211-216 |
| B12 | Med | Thresholds don't reserve output tokens | Compactor.cs:34; Checkpointer.cs:36; AppConfig.cs:98 |
| B13 | Med | Explicit-ctx semantics inconsistent; preset leaks defaults | Program.cs:1243; IMP ContextSizeResolver.cs:31-34; ModelCommand.cs:144; ConfigLoader.cs:218-223 |
| B14 | Med | IMP llama knobs emitted for Prism image without a build check | IMP llama-compose.sh:117-126 |
| B15 | Low | Silent 196608 fallback (release); IMP re-probe only default endpoint | Program.cs:1235-1252; IMP ConversationLoop.cs:357-383 |
| B16 | Low | Four ctx probes with different rules; Strata `/health` unused; no per-connection ctx in backends.json | Program.cs; ReasoningCapabilityCache.cs:100-112; ModelCatalog.ProbeContextWindowsAsync; ContextSizeDetector; BackendDefinition.cs |
| B17 | Low | WT ↔ IMP compile clash (`ResolveContextSize`) | ModelCommand.cs:146; AcpEndpoints.cs:1176 |
| B18 | Low | chars/4 estimates; images count as zero; server `prompt_tokens` unused for auto triggers | TokenEstimate.cs:10, 61; ConversationLoop.cs:362 |
| B19 | Low | Eviction placeholder drops artifact id | SummarySafety.cs:25 |
| B20 | Doc | Release docs say each llama.cpp slot gets full ctx (fixed in IMP) | scripts/lib/inference-settings.sh:109-110; scripts/install.sh:1008 |

---

## 5. Work items (ordered; each independently mergeable)

Each item: files, behavior change, acceptance criteria, tests. Run `dotnet build OpenMono.sln -warnaserror`
and `dotnet test` after each; no new warnings.

### WI-1 Per-session effective context (B1, B2, B15, B16 part)
**Files:** `src/OpenMono.Core/Session/SessionState.cs`, new `src/OpenMono.Core/Session/EffectiveContext.cs`,
`src/OpenMono.Cli/Llm/ContextSizeDetector.cs`, `src/OpenMono.Cli/Utils/ContextSizeResolver.cs`,
`src/OpenMono.Cli/Session/Compactor.cs`, `Checkpointer.cs`, `ConversationLoop.cs`, `Program.cs`,
`src/OpenMono.Cli/Acp/ConversationLoopFactory.cs`, `src/OpenMono.Cli/Rendering/AnsiPainter.cs`,
`src/OpenMono.Cli/Tools/LocalToolExecutor.cs`, `src/OpenMono.HostBridge/TuiFrontend.cs`.
**Change:**
- Add `EffectiveContext { int Size; ContextSizeSource Source; string Endpoint; string? Model; int? Slots; string? BackendKind; DateTime ProbedAtUtc }`
  on `SessionState` (`[JsonIgnore]`; persisted separately in WI-8).
- Add `ContextResolver.ResolveForSessionAsync(SessionState, BackendRegistry, AppConfig, ct)`: pick the
  session's backend (ActiveBackend or default), use **that backend's key** (`BackendRegistry.GetKey`, falling
  back to `config.Llm.ApiKey` only for the default backend), run `ContextSizeDetector`, then apply
  `ContextSizeResolver.Resolve`. Cache by (endpoint, model) for 60 s.
- `Compactor`/`Checkpointer` take `Func<int>` bound to `session.EffectiveContext.Size` (falls back to
  `config.Llm.ContextSize` only when the session has no effective context yet).
- Gauge and usage events read `session.EffectiveContext.Size`.
- After startup, nothing writes `config.Llm.ContextSize` (remove writes at `AcpEndpoints.cs:1175-1176`,
  `ModelCommand.cs:144-146`; `TuiFrontend.SetUsage` writes the bridge session's effective context instead).
- `EnsureContextSizeKnownAsync` (IMP) probes the session backend, not `config.Llm.Endpoint`.
**Acceptance:** two ACP sessions on backends with different ctx each compact at their own threshold and
report their own `context_window`; TUI thresholds change after a backend switch without restart.
**Tests:** `CompactorTests`/`CheckpointerTests`: provider change between calls changes `NeedsCompaction`.
New `ContextResolverTests`: per-backend key used; default-backend fallback key; cache hit; unknown → Source
Unknown. `AcpEndpointsTests`: switching session A does not change session B's `context_window`.

### WI-2 One switch pipeline (B3, B9, B10, B17)
**Files:** `src/OpenMono.Core/Session/SessionSettings.cs`, `src/OpenMono.Cli/Commands/ModelCommand.cs`,
`ModelsCommand.cs`, `ResumeCommand.cs`, `src/OpenMono.Cli/Acp/AcpEndpoints.cs`, `AcpSessionStore.cs`,
`AcpTurnRunner.cs`, `src/OpenMono.Cli/Session/ConversationLoop.cs`, `src/OpenMono.Core/Utils/ReasoningCapabilityCache.cs`.
**Change:** add `SessionSettings.ApplyBackendModelAsync(backend?, model?)` that: sets backend/model; runs
WI-1 resolution; probes reasoning capabilities with the backend's key and stores them under the backend's
endpoint; clamps thinking; computes the current window estimate and, if it exceeds the new checkpoint
threshold, sets `session.Meta.PendingContextShrink = true` and emits an info line
("Context window is now N; the conversation will be checkpointed/compacted before the next request").
`ConversationLoop` honors the flag before the next request. All of `/model`, `/models`, ACP
`POST .../backend`, `/resume` and ACP session load call this one method. Main loop, ACP turn runner and
`AcpSessionStore.ResolvedServerReasoning` look up capabilities by (session backend endpoint, model).
**Acceptance:** `/models` to another backend updates ctx, thinking levels and sampling profile; `/model`
on a keyed non-default backend succeeds (no 401); switching to a smaller window triggers checkpoint or
compaction before the next request, not a server error.
**Tests:** `ModelCommandTests`/`ModelsCommandTests` with a fake HTTP handler per backend; assert bearer per
backend, adoption, clamp, pending-shrink flag. `ConversationLoopTests`: pending flag triggers compaction
before the first LLM call.

### WI-3 Sub-agents and playbooks use the session backend (B4, B5)
**Files:** `src/OpenMono.Cli/Tools/AgentTool.cs`, `src/OpenMono.Cli/Tools/ToolContext.cs`,
`src/OpenMono.Cli/Tools/PlaybookTool.cs`, `src/OpenMono.Cli/Playbooks/PlaybookExecutor.cs`, `Program.cs`.
**Change:** expose `ToolContext.LlmClientFactory` (session backend + model via `LlmClientPool`) and
`ToolContext.EffectiveContext`. `AgentTool` builds the child client from it; child `SessionState` gets the
parent's `ActiveBackend`, `Model` and `EffectiveContext`. Optional per-agent override in config
(`agents.<type>.backend` / `model`) resolved through the same registry. `PlaybookExecutor.ExecuteDetailedAsync`
receives the client, model and reasoning profile per call instead of the constructor's defaults; steps
apply the same pre-request budget check and catch `ContextOverflowException` (trim oldest tool results or
summarize step history, then retry once).
**Acceptance:** with the session on backend X, sub-agent and playbook requests hit X's endpoint with X's
key and model; a playbook step that would overflow is trimmed and retried instead of failing.
**Tests:** `AgentToolTests`: fake pool records endpoint/model per request. `PlaybookExecutorTests`:
model comes from session; overflow → retry once.

### WI-4 Rolling checkpoints (B6)
**Files:** `Checkpointer.cs`, `SummaryPrompt.cs`.
**Change:** when a previous checkpoint exists, the summary input is
`[previous summary as "Earlier summary"] + messages(prevCutoff..cutoff)`; the prompt asks for one merged
summary. `BuildContextWindow` unchanged (latest summary now covers everything).
**Acceptance:** after three checkpoints, a fact from before checkpoint 1 is present in the injected summary
input of checkpoint 3.
**Tests:** `CheckpointerTests`: fake LLM captures summary input; assert previous summary included.

### WI-5 Compact the current window, chunk when needed (B7, B19)
**Files:** `Compactor.cs`, `SummarySafety.cs`, `ConversationLoop.cs`.
**Change:** compaction input = `Checkpointer.BuildContextWindow(session)` minus system and the kept tail
(i.e. latest checkpoint summary + messages after cutoff), not raw history. If the input exceeds the summary
budget (WI-6), summarize in chunks and then summarize the chunk summaries. Eviction placeholder keeps the
artifact id: `[Tool result evicted — was N chars from X; artifact <id>, use ReadOutput]`.
**Acceptance:** a session whose raw history is 3× the window compacts successfully after switching to a
window half the size; the artifact id survives in the summary input.
**Tests:** `CompactorTests`: input built from window; chunking path; placeholder contains id.

### WI-6 Output-aware budgets (B12, B18 part)
**Files:** `Compactor.cs`, `Checkpointer.cs`, `SummarySafety.cs`, `ConversationLoop.cs`, `src/OpenMono.Core/Config/AppConfig.cs`.
**Change:** `budget = ctx − reserve − toolDefTokens`, `reserve = min(MaxOutputTokens, max(4096, ctx/8))`.
Checkpoint at 65% of budget, compaction at 80% of budget (keep the percentages; make them config keys
`context.checkpoint_pct`, `context.compact_pct` with these defaults). Clamp `max_tokens` per request to
`ctx − estimatedPrompt` (minimum 1024). Summary prompt guard also reserves the 4096 summary output.
When the last response's `prompt_tokens` is newer than the last message change, use it instead of chars/4.
Count image parts at a fixed configurable estimate (`context.image_tokens`, default 1280, matching
`--image-max-tokens`).
**Acceptance:** with a 32k per-slot window and 16384 max output, compaction triggers before the prompt
leaves less than the reserve; no request is sent whose prompt + max_tokens exceeds ctx.
**Tests:** threshold table tests in `CompactorTests`/`CheckpointerTests`; `ConversationLoopTests` asserts
clamped `MaxTokens`.

### WI-7 Overflow detection on 4xx (B8)
**Files:** `src/OpenMono.Cli/Llm/OpenAiCompatClient.cs`, `ContextOverflowException.cs`, `AnthropicClient.cs` (same rule).
**Change:** for any 4xx/5xx, read the body; if `ContextOverflowException.IsOverflow(body, status)` or the
JSON error type is `exceed_context_size_error`, throw `ContextOverflowException`. Do not retry 4xx other than
408/429. Keep the vision-strip 400 path first.
**Acceptance:** a 400 overflow body triggers one compact-and-retry, no HTTP retries.
**Tests:** `OpenAiCompatClientTests` with canned 400 bodies from stock llama.cpp, the Prism image and
Strata (captured in VQ-2), plus a 400 vision error still taking the vision path.

### WI-8 Persistence and resume (B11) — keep JSON compatibility
**Files:** `src/OpenMono.Cli/Session/SessionManager.cs`, `src/OpenMono.Core/Session/CheckpointEntry.cs`,
`SessionHeader` (in SessionManager.cs), `AcpSessionStore.cs`, `SessionReattach.cs`.
**Change:** delete `.checkpoints.json` when `Checkpoints.Count == 0` on save. Add optional fields
`Model`, `Backend`, `ContextSize` to `CheckpointEntry` and `ContextSize`, `ContextSizeSource` to the header
(all nullable; old files load unchanged). On load, drop checkpoints whose `CutoffMessageIndex` exceeds the
message count or whose first message after the cutoff doesn't match (migration of old stale files; log a
warning). `RefreshIfDiskNewer` replaces checkpoints only when the disk revision is newer, not when the count
is larger. Resume calls WI-2's pipeline so ctx is re-resolved and a smaller window sets the pending flag.
**Acceptance:** compact → save → reload restores no checkpoints; old session files without the new fields
load; resuming onto a smaller window compacts before the first request.
**Tests:** `SessionManagerTests` (round-trip, old-format fixture, stale-file migration),
`AcpSessionStoreTests` (no resurrection after compaction).

### WI-9 Backend-aware detection and server flags (B14, B16)
**Files:** `ContextSizeDetector.cs`, `src/OpenMono.Cli/Llm/BackendDefinition.cs`, `BackendRegistry.cs`,
`scripts/lib/llama-compose.sh`, `scripts/lib/prism.sh`, `scripts/lib/versions.sh` / versions.json,
`docs/STRATA.md`, `docs/MODELS.md`.
**Change:** detector adds `/health` `max_context` (Strata) after `/props`, and records `BackendKind`
(`llama.cpp`, `llama.cpp-fork`, `strata`, `unknown`) from `/props` `build_info` / `/health` shape. Add optional
`context_size` to `BackendDefinition` (backends.json, nullable, used only when the server reports nothing).
Replace the other ctx probes (`ReasoningCapabilityCache.ProbeAsync` ctx part,
`ModelCatalog.ProbeContextWindowsAsync`, `Program.TryDetectActualModelAsync` ctx part) with the detector.
In `llama-compose.sh`, emit `--spec-type`, `--ctx-checkpoints`, `--checkpoint-min-step`, `--kv-unified`,
`--cache-ram` only when the image's build supports them (pin the Prism image tag in versions.json and record
its upstream build number; skip unsupported flags with a warning).
**Acceptance:** each backend reports the right ctx and kind in the startup log; enabling a knob on a Prism
image that lacks it does not stop the server.
**Tests:** `ContextSizeDetectorTests` with fixtures for each backend; `tests/scripts/test-compose-override.sh`
cases for the Prism image.

### WI-10 Explicit configuration semantics (B13)
**Files:** `ContextSizeResolver.cs`, `ConfigLoader.cs`, `AppConfig.cs` (`ModelPresetSettings`).
**Change:** an explicit `llm.context_size` / `OPENMONO_CONTEXT_SIZE` **caps** the server value
(`min(server, explicit)`), everywhere (startup, switch, resume). Preset `ContextSize` and `Endpoint` become
nullable so an active preset doesn't overwrite them with defaults (JSON stays compatible: missing → null).
**Acceptance:** explicit 32768 against a 131072 server → 32768; preset without `endpoint` leaves
`llm.endpoint` unchanged.
**Tests:** `ConfigLoaderTests`, `ContextSizeResolverTests`.

### WI-11 Docs
**Files:** `docs/CONFIG.md`, `docs/STRATA.md`, `docs/SETUP.md`, `scripts/install.sh:1008` (release text).
**Change:** document per-session context, thresholds/keys from WI-6, per-backend slot semantics, and that
`--ctx-checkpoints`/`--cache-ram` are server caches unrelated to agent checkpoints.

---

## 6. Open verification questions (answer before WI-7 and WI-9)

Run against each live server (stock llama.cpp, Bonsai image, Strata). `$KEY` is that backend's API key.

- **VQ-1 Which field carries the per-slot context?**
  ```
  curl -s -H "Authorization: Bearer $KEY" http://HOST:7474/props | jq '{n_ctx, d: .default_generation_settings.n_ctx, total_slots, build_info}'
  curl -s -H "Authorization: Bearer $KEY" http://HOST:7474/slots | jq '[.[].n_ctx]'
  curl -s http://HOST:7474/health   # Strata: max_context
  ```
- **VQ-2 What does an overflow look like?** Send a prompt larger than the window and record status + body:
  ```
  python3 - <<'PY' > /tmp/big.json
  import json; print(json.dumps({"model":"x","messages":[{"role":"user","content":"word "*400000}],"max_tokens":16}))
  PY
  curl -s -o /tmp/ovf.txt -w '%{http_code}\n' -H "Authorization: Bearer $KEY" -H 'Content-Type: application/json' \
       --data @/tmp/big.json http://HOST:7474/v1/chat/completions; head -c 400 /tmp/ovf.txt
  ```
- **VQ-3 Bonsai image base build and flag support:**
  ```
  docker run --rm --entrypoint /app/llama-server startuphakk/prism-llama.cpp_cuda:latest --version
  docker run --rm --entrypoint /app/llama-server startuphakk/prism-llama.cpp_cuda:latest --help | grep -E 'spec-type|ctx-checkpoints|cache-ram|kv-unified'
  ```
  (Adjust the binary path if the image uses a different entrypoint: `docker inspect -f '{{.Config.Entrypoint}}' <image>`.)
- **VQ-4 Does the server re-prefill fully after a checkpoint/compaction?** Watch the server log during a
  compaction for "forcing full prompt re-processing" (llama.cpp/Bonsai) and compare timings with and without
  `LLAMA_CTX_CHECKPOINTS` / `LLAMA_CACHE_RAM`.
- **VQ-5 Strata slot behavior under a summary call:** run a long turn, trigger `/compact`, then check
  `GET /v1/status` concurrency and next-turn prefill time.

---

## 7. Constraints

- **Generic code only.** No product-, customer-, security- or scanning-specific names, comments, config
  keys or tests. Use neutral examples.
- **Session and JSON compatibility.** New fields are optional/nullable; old `.jsonl`, `.checkpoints.json`,
  `backends.json`, `settings.json` and `reasoning-capabilities.json` files must load. Migrate stale data on
  load (WI-8); never require users to delete session files.
- **Image processing stays on the GPU.** Do not change the mmproj default (keep projector offload on;
  `LLAMA_MMPROJ_OFFLOAD` stays opt-in for small-VRAM hosts). Image token estimates are for budgeting only.
- **No slot pinning.** Do not send `id_slot` or otherwise pin requests to slots; rely on server-side
  cache (`--cache-ram`, prefix similarity) instead.
- Keep `RoutingLlmClient` semantics (session model authoritative) and the WT `SessionSettings`
  revision/merge pipeline.
- **Related work, out of scope here but don't conflict:** parallel tool calls (the dispatcher must keep
  using one session budget), and sub-agent endpoint routing (WI-3 is the routing fix; any separate routing
  change should reuse `ToolContext.LlmClientFactory`).
- No pushes; one commit per work item on a feature branch; tests and `-warnaserror` build green per item.

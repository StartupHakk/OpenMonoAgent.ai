# Sampling A/B Benchmark

Measures whether `llm.sampling_overrides` (`non_thinking` / `thinking`, plus the
`OPENMONO_NONTHINKING_PRESENCE_PENALTY` / `OPENMONO_THINKING_PRESENCE_PENALTY`
env overrides) actually improves agentic coding results for a given model, by
comparing two arms of the agent on a fixed task suite.

## What is being compared

| Arm | Settings written to the task repo |
|---|---|
| `baseline` | `{}` — no `llm` sampling keys at all, i.e. today's behavior. This is the control. |
| `override` | `llm.sampling_overrides.non_thinking.presence_penalty` and `.thinking.presence_penalty` only, from `BENCH_NONTHINKING_PRESENCE_PENALTY` / `BENCH_THINKING_PRESENCE_PENALTY` (defaults `0` / `0.5`). No other sampling keys. |

With no overrides configured anywhere, request building must be byte-identical
to pre-feature builds — the regression tests in `ConversationLoopTests` enforce
that, so the baseline arm is a true control.

## Plan

1. For each arm × each of the 5 fixed tasks: create a fresh `mktemp -d` git
   repo, seed task files, write the arm's `.openmono/settings.json`, commit.
2. Start the agent headlessly: `docker run --rm … <image> --acp-only` with the
   repo bind-mounted — the same ACP HTTP API the editor extension uses
   (`GET /api/v1/discovery` → `POST /api/v1/sessions` →
   `POST /api/v1/sessions/{id}/turn`, SSE stream). The harness itself never
   talks to an inference server; the agent's `llm.endpoint` decides where
   inference goes.
3. One prompt per task, hard `BENCH_TASK_TIMEOUT` per turn.
4. Verdict comes from the task's check command (e.g. `pytest -q`), executed in
   the repo after the turn — never from the model's prose.
5. One CSV row per run; compare pass-rates, wall time and tool-call counts
   across arms.

## Task suite (fixed, generic, portable)

| id | task | check |
|---|---|---|
| t01_fizzbuzz | write fizzbuzz.py + pytest tests, run them | `python3 -m pytest -q test_fizzbuzz.py` |
| t02_wordcount | write wordcount.py + tests | `python3 -m pytest -q test_wordcount.py` |
| t03_linkedlist | write linked.py + tests | `python3 -m pytest -q test_linked.py` |
| t04_csvstats | summarize a seeded `data.csv`, match self-computed `expected.txt` | `python3 stats.py > actual.txt && diff -q expected.txt actual.txt` |
| t05_fixbug | fix a seeded off-by-one bug, existing test must pass | `python3 -m pytest -q test_buggy.py` |

The prompts reference only seeded files — no knowledge of any particular repo —
so the suite is reusable for any model/server the agent is pointed at.

## Metrics (CSV columns)

`timestamp, variant, task, status, wall_seconds, tool_calls, stream_errors, run_dir`

- **status** — `pass` when the check command exits 0; `fail` otherwise;
  `error` when the SSE stream carried `event: error` frames.
- **wall_seconds** — time from turn POST to stream end (includes first-token
  latency; comparable only between runs against the same server).
- **tool_calls** — count of `event: tool_start` frames in the SSE log.
- **stream_errors** — count of `event: error` frames.

### Known measurement limitations (be honest about these)

- **JSON-argument repairs are not observable end-to-end.** Malformed
  tool-call JSON is repaired/dropped silently inside the loop
  (`MessageSanitizer.IsValidJsonObject` in `OpenAiCompatClient`,
  `AnthropicClient`, `ConversationLoop` — a malformed call becomes a user-visible
  *warning* in interactive TUI mode only, or is dropped). The headless SSE
  stream has no "repair" event, so the harness counts `tool_start`/`error`
  events instead. If repair-rate measurement is needed later, that requires a
  small product change (e.g. a counter in the session journal) — deliberately
  out of scope here.
- **No single-prompt CLI mode.** `openmono` has only interactive TUI/classic and
  the `--acp-only` server; the ACP route is therefore the only headless path.
- A/B noise: same model server, run arms interleaved or repeated (e.g. 3
  repetitions via `--only` and renaming the CSV) and compare distributions,
  not single runs.

## How to run

Dry run — prints the exact plan (arms, settings overlays, tasks, checks, CSV
header) and contacts **nothing**:

```bash
bash -n scripts/bench/sampling-ab.sh     # syntax check
bash scripts/bench/sampling-ab.sh --dry-run
```

Real run (you do this, on a box with docker + the agent image + a reachable
model server configured for it):

```bash
OPENMONO_IMAGE=openmono/agent:latest \
BENCH_NONTHINKING_PRESENCE_PENALTY=0 \
BENCH_THINKING_PRESENCE_PENALTY=0.5 \
scripts/bench/sampling-ab.sh
```

Options/env: `--only baseline,override`, `BENCH_TASK_TIMEOUT` (default 600s),
`BENCH_CSV` (default `./sampling-ab-<UTC date>.csv`), `BENCH_KEEP_TMP=1` to
keep the temp workdirs for post-mortems.

## Reading the results

```bash
column -s, -t sampling-ab-20261118.csv
# quick aggregate:
awk -F, 'NR>1{t[$2" "$3]++; if($4=="pass")p[$2" "$3]++; w[$2]+=$5; c[$2]+=$6}
         END{for(k in t) printf "%-25s %d/%d  wall=%ss tools=%d\n", k, p[k], t[k], w[k], c[k]}' \
    sampling-ab-20261118.csv
```

Decide per task family first (does the override arm win where repetition /
refusal loops were the suspected failure mode?), then overall. A win needs both
a higher pass-rate *and* not-worse wall time — presence penalties that suppress
repetition can raise tool-call counts (more retries) while lowering pass-rate.

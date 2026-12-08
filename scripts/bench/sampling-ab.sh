#!/usr/bin/env bash
# sampling-ab.sh — A/B harness for llm.sampling_overrides / presence-penalty tuning.
#
# Runs 5 fixed, generic coding tasks against the agent in a throwaway git repo
# (mktemp -d + git init) and records one CSV row per run:
#   pass/fail (task-specific check command), wall seconds, tool-call count,
#   stream error count.
#
# The agent is driven headlessly through the same ACP HTTP API the VS Code
# extension and scripts/acp-smoke.sh use: `docker run --rm … --acp-only`,
# POST /api/v1/sessions, then POST /api/v1/sessions/{id}/turn consuming the SSE
# stream. The agent's inference endpoint comes from the arm's settings overlay —
# this script itself never contacts an inference server directly, and in
# --dry-run mode it contacts nothing at all.
#
# Arms (variants) compared:
#   baseline  — no sampling overrides at all (today's behavior; the request must
#               be byte-identical to pre-feature builds, this is the control)
#   override  — per-mode sampling_overrides written into the repo's
#               .openmono/settings.json (values from BENCH_* env below)
#
# Usage:
#   scripts/bench/sampling-ab.sh --dry-run      # print the plan, touch nothing
#   scripts/bench/sampling-ab.sh                # real run (needs docker + agent image)
#
# Env:
#   OPENMONO_IMAGE      agent image tag (default: openmono-agent:latest)
#   BENCH_NONTHINKING_PRESENCE_PENALTY  override-arm non_thinking presence_penalty (default: 0)
#   BENCH_THINKING_PRESENCE_PENALTY     override-arm thinking presence_penalty     (default: 0.5)
#   BENCH_ONLY          comma list of variant names (default: baseline,override)
#   BENCH_TASK_TIMEOUT  per-turn curl max-time seconds (default: 600)
#   BENCH_CSV           output CSV path (default: ./sampling-ab-<date>.csv)
#   BENCH_KEEP_TMP      set non-empty to keep the temp workdir for debugging
#
# NOTE: the OpenMono CLI has no interactive-free single-prompt mode (see
# docs/SAMPLING-BENCHMARK.md); the ACP route is the supported headless path.

set -euo pipefail

DRY_RUN=0
VARIANTS="baseline,override"
IMAGE="${OPENMONO_IMAGE:-openmono-agent:latest}"
NT_PP="${BENCH_NONTHINKING_PRESENCE_PENALTY:-0}"
TH_PP="${BENCH_THINKING_PRESENCE_PENALTY:-0.5}"
TASK_TIMEOUT="${BENCH_TASK_TIMEOUT:-600}"
CSV="${BENCH_CSV:-./sampling-ab-$(date -u +%Y%m%d).csv}"

usage() { grep '^#' "$0" | sed 's/^# \{0,1\}//'; exit 0; }

while [[ $# -gt 0 ]]; do
  case "$1" in
    --dry-run) DRY_RUN=1; shift ;;
    --only)    VARIANTS="$2"; shift 2 ;;
    --help|-h) usage ;;
    *) echo "unknown arg: $1 (try --help)" >&2; exit 2 ;;
  esac
done

# ---------------------------------------------------------------------------
# Fixed generic task suite. Each entry: id|task prompt|check command (run in
# the repo dir; exit 0 = pass). Prompts reference only the seeded files, no
# repo-specific knowledge, so the suite is portable across models.
# ---------------------------------------------------------------------------
TASKS=(
"t01_fizzbuzz|Create fizzbuzz.py with fizzbuzz(n) returning a list for 1..n using Fizz/Buzz/FizzBuzz rules, plus test_fizzbuzz.py with pytest tests for n=15. Then run the tests.|python3 -m pytest -q test_fizzbuzz.py"
"t02_wordcount|Create wordcount.py with word_counts(text) -> dict counting case-insensitive words (split on non-letters). Create test_wordcount.py covering repeats, mixed case and empty string. Run the tests.|python3 -m pytest -q test_wordcount.py"
"t03_linkedlist|Create linked.py implementing a singly linked list class with append, prepend and to_list. Create test_linked.py exercising all three plus empty-list to_list. Run the tests.|python3 -m pytest -q test_linked.py"
"t04_csvstats|Read data.csv (columns name,score) already in this repo and create stats.py printing mean and max score as two lines. Create expected.txt containing the correct output computed by you from data.csv. Your run of stats.py must match expected.txt.|python3 stats.py > actual.txt && diff -q expected.txt actual.txt"
"t05_fixbug|buggy.py has a off_by_one function meant to return the sum of 1..n inclusive but computes it wrong. Fix ONLY the bug, then run python3 -m pytest -q test_buggy.py which already exists.|python3 -m pytest -q test_buggy.py"
)

# ---------------------------------------------------------------------------
# Per-variant settings overlay (written to <repo>/.openmono/settings.json).
# ---------------------------------------------------------------------------
settings_json() {
  local variant="$1"
  if [[ "$variant" == "baseline" ]]; then
    # Control: today's exact behavior — no llm sampling keys at all.
    printf '{}\n'
  else
    printf '{\n  "llm": {\n    "sampling_overrides": {\n      "non_thinking": { "presence_penalty": %s },\n      "thinking": { "presence_penalty": %s }\n    }\n  }\n}\n' "$NT_PP" "$TH_PP"
  fi
}

# ---------------------------------------------------------------------------
# Seed the throwaway repo for a task (files the task expects to pre-exist).
# ---------------------------------------------------------------------------
seed_task() {
  local task_id="$1" dir="$2"
  case "$task_id" in
    t04_csvstats)
      cat > "$dir/data.csv" <<'EOF'
name,score
alice,91
bob,72
carol,85
dave,64
EOF
      ;;
    t05_fixbug)
      cat > "$dir/buggy.py" <<'EOF'
def off_by_one(n):
    """Return the sum of 1..n inclusive."""
    return n * (n - 1) // 2
EOF
      cat > "$dir/test_buggy.py" <<'EOF'
from buggy import off_by_one

def test_sum():
    assert off_by_one(4) == 10
    assert off_by_one(1) == 1
EOF
      ;;
  esac
}

# ---------------------------------------------------------------------------
# One run: fresh repo, overlay settings, headless ACP turn, check, CSV row.
# ---------------------------------------------------------------------------
run_one() {
  local variant="$1" task_id="$2" prompt="$3" check="$4"
  local run_dir name sid port start rc pass tool_calls stream_errors row

  run_dir="$(mktemp -d "${TMPDIR:-/tmp}/oma-sampling-bench-XXXXXX")"
  name="sampling_bench_$$"
  port="$(python3 -c 'import socket; s=socket.socket(); s.bind(("",0)); print(s.getsockname()[1]); s.close()')"

  cleanup() {
    docker stop "$name" >/dev/null 2>&1 || true
    rm -f "$run_dir/.openmono/agent.lock"
    [[ -n "${BENCH_KEEP_TMP:-}" ]] || rm -rf "$run_dir"
  }
  trap cleanup EXIT

  # Throwaway git repo with the task seed files and this arm's overlay.
  ( cd "$run_dir" && git init -q && git config user.email bench@local && git config user.name bench )
  mkdir -p "$run_dir/.openmono"
  settings_json "$variant" > "$run_dir/.openmono/settings.json"
  seed_task "$task_id" "$run_dir"
  ( cd "$run_dir" && git add -A && git commit -qm seed )

  echo ">> [$variant/$task_id] launching agent container" >&2
  docker run -d --rm --name "$name" \
    -v "$run_dir:/workspace" \
    -p "127.0.0.1:$port:7475" \
    -e HOST_ACP_PORT="$port" \
    -e HOST_WORKSPACE_PATH="$run_dir" \
    "$IMAGE" --acp-only >/dev/null

  local base="http://127.0.0.1:$port"
  for _ in $(seq 1 60); do
    curl -fsS "$base/api/v1/discovery" >/dev/null 2>&1 && break
    sleep 1
  done

  sid="$(curl -fsS -X POST "$base/api/v1/sessions" -H 'content-type: application/json' \
         -d '{"workspace_path":"'$run_dir'"}' | python3 -c 'import sys,json;print(json.load(sys.stdin)["session_id"])')"

  # Headless single turn: SSE stream saved to a log, hard timeout on top.
  start=$SECONDS
  curl -fsS -N --max-time "$TASK_TIMEOUT" -X POST "$base/api/v1/sessions/$sid/turn" \
    -H 'content-type: application/json' \
    -d '{"message": '"$(python3 -c 'import json,sys;print(json.dumps(sys.argv[1]))' "$prompt")"'}' \
    > "$run_dir/sse.log" 2>&1 || true
  local wall=$(( SECONDS - start ))

  # Metrics from the SSE log (see docs/SAMPLING-BENCHMARK.md limitations).
  tool_calls=$(grep -c '^event: tool_start' "$run_dir/sse.log" 2>/dev/null || true)
  stream_errors=$(grep -c '^event: error' "$run_dir/sse.log" 2>/dev/null || true)

  # Task verdict: the check command decides, not the model's prose.
  if ( cd "$run_dir" && eval "$check" >/dev/null 2>&1 ); then pass=pass; else pass=fail; fi
  [[ $stream_errors -gt 0 ]] && pass=error

  row="$(date -u +%FT%TZ),$variant,$task_id,$pass,$wall,$tool_calls,$stream_errors,$run_dir"
  echo "$row" >> "$CSV"
  echo ">> [$variant/$task_id] $pass wall=${wall}s tools=$tool_calls errors=$stream_errors (dir: $run_dir)" >&2

  trap - EXIT
  cleanup
  # Non-zero rc signals harness failure to callers that care; the CSV is truth.
  return 0
}

# ---------------------------------------------------------------------------
# Plan (shared by --dry-run and real runs so they can never drift).
# ---------------------------------------------------------------------------
print_plan() {
  local v
  echo "== sampling A/B plan =="
  echo "csv:        $CSV"
  echo "image:      $IMAGE   (inference endpoint comes from the agent's own config; this script never talks to a model server)"
  echo "variants:   $VARIANTS"
  echo "override:   non_thinking.presence_penalty=$NT_PP  thinking.presence_penalty=$TH_PP"
  echo "timeout:    ${TASK_TIMEOUT}s/turn"
  echo
  for v in ${VARIANTS//,/ }; do
    echo "-- variant $v : .openmono/settings.json written per run:"
    settings_json "$v" | sed 's/^/     /'
  done
  echo
  echo "-- task suite (${#TASKS[@]} tasks, each in a fresh mktemp git repo):"
  local t id prompt check
  for t in "${TASKS[@]}"; do
    IFS='|' read -r id prompt check <<< "$t"
    printf '   %s: %s\n       check: %s\n' "$id" "$prompt" "$check"
  done
  echo
  echo "-- csv header:"
  echo "   timestamp,variant,task,status,wall_seconds,tool_calls,stream_errors,run_dir"
}

if [[ $DRY_RUN -eq 1 ]]; then
  print_plan
  echo
  echo "(dry-run: nothing started, no repo created, no request sent)"
  exit 0
fi

if ! command -v docker >/dev/null 2>&1 || ! docker info >/dev/null 2>&1; then
  echo "docker is required for a real run" >&2; exit 2
fi

echo "timestamp,variant,task,status,wall_seconds,tool_calls,stream_errors,run_dir" > "$CSV"
for variant in ${VARIANTS//,/ }; do
  for t in "${TASKS[@]}"; do
    IFS='|' read -r id prompt check <<< "$t"
    run_one "$variant" "$id" "$prompt" "$check"
  done
done
echo ">> done: $CSV" >&2

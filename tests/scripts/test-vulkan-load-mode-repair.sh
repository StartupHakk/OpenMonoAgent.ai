#!/usr/bin/env bash
# openmono upgrade: an earlier Vulkan override passes --no-mmap, which llama.cpp
# b10875+ refuses. om_llama_repair_no_mmap swaps that one line for --load-mode
# (after a timestamped backup), leaves Prism and unknown builds alone, and is
# idempotent. Self-contained: no Docker.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }
# shellcheck source=/dev/null
source "$REPO/scripts/lib/llama-compose.sh"

T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT
STOCK="ghcr.io/ggml-org/llama.cpp:server-vulkan-b13119"

# An override as install.sh wrote it before the change.
old_override() { # <file> [image]
    cat > "$1" <<YAML
services:
  llama-server:
    image: \${LLAMA_IMAGE:-${2:-ghcr.io/ggml-org/llama.cpp:server-vulkan-b12110}}
    command: >
      --model /models/\${MODEL_NAME}
      --ctx-size \${CTX_SIZE:-196608}
      --no-mmap
      --threads \${LLAMA_THREADS:-8}
      --cache-type-k \${KV_CACHE_K:-q8_0}
YAML
}

# 1. Stock b13119: replaced, backup kept, nothing else changed.
mkdir -p "$T/a"; f="$T/a/docker-compose.override.yml"; old_override "$f"; cp "$f" "$T/a.orig"
bak="$(om_llama_repair_no_mmap "$f" "$STOCK")"; rc=$?
[[ $rc -eq 0 ]] && ok "stock b13119: repaired (rc 0)" || bad "stock b13119: rc $rc"
grep -qxF '      --load-mode ${LLAMA_LOAD_MODE:-none}' "$f" && ok "--no-mmap replaced by --load-mode none" || bad "no --load-mode line: $(cat "$f")"
grep -q -- '--no-mmap' "$f" && bad "--no-mmap still present" || ok "--no-mmap gone"
[[ -n "$bak" && -f "$bak" && "$(dirname "$bak")" == "$T/a" && "$bak" == "$f.bak."* ]] && ok "backup in the same dir: ${bak##*/}" || bad "backup missing: '$bak'"
cmp -s "$bak" "$T/a.orig" && ok "backup is the original file" || bad "backup differs from the original"
[[ "$(diff "$T/a.orig" "$f" | grep -c '^[<>]')" == "2" ]] && ok "only the one line changed" || bad "diff: $(diff "$T/a.orig" "$f")"

# 2. Idempotent: a second run changes nothing and writes no second backup.
cp "$f" "$T/a.fixed"
om_llama_repair_no_mmap "$f" "$STOCK" >/dev/null; rc=$?
[[ $rc -eq 1 ]] && ok "already fixed: nothing to do (rc 1)" || bad "already fixed: rc $rc"
cmp -s "$f" "$T/a.fixed" && ok "already fixed: file untouched" || bad "already fixed: file changed"
[[ "$(find "$T/a" -name '*.bak.*' | wc -l)" == "1" ]] && ok "already fixed: no new backup" || bad "already fixed: extra backups"

# 3. The row's load mode (the saved Qwen4 780M decision).
mkdir -p "$T/b"; f="$T/b/o.yml"; old_override "$f"
printf '{"use_qwen4":true,"backend":"llama","model_file":"Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf","docker":{"load_mode":"mmap"}}\n' > "$T/b/qwen4-server.json"
mode="$(om_llama_saved_load_mode "$T/b/qwen4-server.json" "Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf")"
[[ "$mode" == "mmap" ]] && ok "saved Qwen4 780M decision: load mode mmap" || bad "saved load mode: '$mode'"
[[ -z "$(om_llama_saved_load_mode "$T/b/qwen4-server.json" "Qwen3.6-35B-A3B-UD-Q4_K_XL.gguf")" ]] \
    && ok "saved decision for another model: no load mode" || bad "load mode applied to another model"
[[ -z "$(om_llama_saved_load_mode "$T/b/missing.json" x)" ]] && ok "no saved decision: no load mode" || bad "missing decision gave a mode"
om_llama_repair_no_mmap "$f" "$STOCK" "$mode" >/dev/null
grep -qxF '      --load-mode ${LLAMA_LOAD_MODE:-mmap}' "$f" && ok "Qwen4 780M row: --load-mode mmap" || bad "row load mode: $(cat "$f")"

# 4. Prism and unknown or old builds: untouched, no backup.
for case in "prism|startuphakk/prism-llama.cpp_vulkan:latest|startuphakk/prism-llama.cpp_vulkan:latest" \
            "prism-in-file|$STOCK|startuphakk/prism-llama.cpp_vulkan:latest" \
            "unknown|example.test/llama-vulkan:custom|" \
            "old-b10874|ghcr.io/ggml-org/llama.cpp:server-vulkan-b10874|"; do
    IFS='|' read -r name img fileimg <<<"$case"
    mkdir -p "$T/$name"; f="$T/$name/o.yml"; old_override "$f" "$fileimg"; cp "$f" "$T/$name.orig"
    om_llama_repair_no_mmap "$f" "$img" >/dev/null; rc=$?
    [[ $rc -eq 1 ]] && cmp -s "$f" "$T/$name.orig" && ok "$name: untouched" || bad "$name: rc $rc or changed"
    [[ "$(find "$T/$name" -name '*.bak.*' | wc -l)" == "0" ]] && ok "$name: no backup" || bad "$name: backup written"
done
om_llama_repair_no_mmap "$T/none.yml" "$STOCK" >/dev/null; rc=$?
[[ $rc -eq 1 ]] && ok "no override: nothing to do" || bad "no override: rc $rc"

# 5. openmono upgrade wires it in for the Vulkan flavor, after the image is set.
OM="$REPO/openmono"
blk="$(awk '/^_om_upgrade_refresh_llama\(\)/{f=1} f{print} f&&/^}/{exit}' "$OM")"
grep -q '"$flavor" == "vulkan" ]] && _om_upgrade_repair_no_mmap "$target" && repaired=1' <<<"$blk" \
    && ok "upgrade repairs when already at the pin" || bad "upgrade: no repair at the pin"
awk '/_om_upgrade_set_llama_image_env "\$target"/{s=NR} /_om_upgrade_repair_no_mmap "\$target"$/{if(s && NR==s+1) f=1} END{exit !f}' <<<"$blk" \
    && ok "upgrade repairs after pointing docker/.env at the new image" || bad "upgrade: no repair after the image update"
fn="$(awk '/^_om_upgrade_repair_no_mmap\(\)/{f=1} f{print} f&&/^}/{exit}' "$OM")"
mkdir -p "$T/up/docker" "$T/up/state"; old_override "$T/up/docker/docker-compose.override.yml"
cp "$T/b/qwen4-server.json" "$T/up/state/"
out="$(
    # shellcheck disable=SC2034  # read by the eval'd upgrade function
    DOCKER_DIR="$T/up/docker" OPENMONO_STATE_DIR="$T/up/state"
    info() { echo "INFO $*"; }
    _env_get() { [[ "$1" == MODEL_NAME ]] && echo "Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf"; }
    eval "$fn"
    _om_upgrade_repair_no_mmap "$STOCK"; echo "rc=$?"
    _om_upgrade_repair_no_mmap "$STOCK"; echo "rc=$?"
)"
[[ "$(grep -c '^INFO ' <<<"$out")" == "1" ]] && ok "upgrade prints one line: $(grep '^INFO' <<<"$out" | cut -c1-90)..." || bad "upgrade output: $out"
grep -q 'INFO .*--no-mmap → --load-mode ${LLAMA_LOAD_MODE:-mmap}.*backup ' <<<"$out" && ok "the line names the change and the backup" || bad "line: $out"
[[ "$(grep -c '^rc=' <<<"$out") $(grep '^rc=' <<<"$out" | tr '\n' ' ')" == "2 rc=0 rc=1 " ]] && ok "second upgrade run: no change" || bad "rcs: $out"
grep -qxF '      --load-mode ${LLAMA_LOAD_MODE:-mmap}' "$T/up/docker/docker-compose.override.yml" && ok "upgrade used the saved row's mode" || bad "upgrade override: $(cat "$T/up/docker/docker-compose.override.yml")"

echo "$pass passed, $fail failed"
[[ $fail -eq 0 ]]

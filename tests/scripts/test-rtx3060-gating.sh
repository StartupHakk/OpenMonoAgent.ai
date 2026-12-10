#!/usr/bin/env bash
# RTX 3060 12 GB gating must not change: Inkling 2 Mini below 12 GiB and at 28+ GiB,
# Qwen4 12gb-ram16 at 12-27 GiB. Checks the Qwen4 selector, the 3060 detector, and
# the installer decision (the detector, Qwen4 probe and Inkling carve-out block,
# lifted from scripts/install.sh and run with mocked probes). No GPU, no network.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

export QWEN4_MOCK=1 QWEN4_MOCK_CPUFLAGS="avx avx2 fma f16c" QWEN4_MOCK_DISK_ROTATIONAL=0 QWEN4_MOCK_DISK_MBPS=1000 QWEN4_MOCK_CUDA=13.0
unset OPENMONO_QWEN4_PROFILE QWEN4_PROFILE_OVERRIDE OPENMONO_MODEL OPENMONO_SETUP_OPTIONS OPENMONO_INFERENCE_BACKEND
CARD="NVIDIA GeForce RTX 3060"

# 1. Selector.
selector() { # name vram ram -> "profile/use"
    QWEN4_MOCK_GPUS="$1,$2,8.6" QWEN4_MOCK_RAM_GIB="$3" bash "$REPO/scripts/qwen4.sh" detect 2>/dev/null \
        | awk -F= '/^QWEN4_PROFILE=/{p=$2} /^QWEN4_USE=/{u=$2} END{gsub(/\047/,"",p); print p "/" u}'
}
for pair in 8:llama/0 11:llama/0 12:12gb-ram16/1 16:12gb-ram16/1 24:12gb-ram16/1 27:12gb-ram16/1 \
            28:llama/0 30:llama/0 32:llama/0 64:llama/0 128:llama/0; do
    r="${pair%%:*}"; want="${pair#*:}"; got="$(selector "$CARD" 12288 "$r")"
    [[ "$got" == "$want" ]] && ok "selector 3060 @ $r GiB -> $want" || bad "selector 3060 @ $r GiB: got $got, want $want"
done

# 2. Detector.
detector() { # ram -> "profile/ctx/kv"
    RTX3060_GPU_QUERY="0, $CARD, 12288" RTX3060_MEM_KB=$(( $1 * 1048576 + 524288 )) \
        bash "$REPO/scripts/rtx3060-12gb.sh" detect 2>/dev/null \
        | awk -F= '/^RTX3060_RAM_PROFILE=/{p=$2} /^RTX3060_CONTEXT=/{c=$2} /^RTX3060_KV=/{k=$2} END{print p "/" c "/" k}'
}
for pair in 8:16gb/32768/k8v4 16:16gb/32768/k8v4 24:32gb/65536/k8v8 28:32gb/65536/k8v8 32:32gb/65536/k8v8 64:32gb/65536/k8v8; do
    r="${pair%%:*}"; want="${pair#*:}"; got="$(detector "$r")"
    [[ "$got" == "$want" ]] && ok "detector 3060 @ $r GiB -> $want" || bad "detector 3060 @ $r GiB: got $got, want $want"
done

# 3. Installer decision: run install.sh's 3060 detect + Qwen4 probe + carve-out block.
BLOCK="$(awk '/_rtx3060_detect="\$\(bash/{f=1} /# Unified picker/{f=0} f' "$REPO/scripts/install.sh")"
if [[ -z "$BLOCK" ]] || ! grep -q 'QWEN4_USE' <<<"$BLOCK" || ! grep -q '_RTX3060_SERVING=1' <<<"$BLOCK"; then
    bad "could not lift the RTX 3060 block from scripts/install.sh"
else
    installer() { # name vram ram -> final pick
        (
            info() { :; }; warn() { :; }; ok() { :; }
            # GPU_MODE and the _RTX3060_* flags are read by the eval'd install.sh block.
            SCRIPT_DIR="$REPO/scripts"; _RTX3060_PROFILE=0; _RTX3060_SERVING=0
            # shellcheck disable=SC2034
            GPU_MODE=1
            export QWEN4_MOCK_GPUS="$1,$2,8.6" QWEN4_MOCK_RAM_GIB="$3"
            export RTX3060_GPU_QUERY="0, $1, $2" RTX3060_MEM_KB=$(( $3 * 1048576 + 524288 ))
            eval "$BLOCK"
            if [[ "$_RTX3060_SERVING" == 1 ]]; then echo "inkling-$RTX3060_RAM_PROFILE-$STRATA_CONTEXT-$STRATA_KV"
            elif [[ "${QWEN4_USE:-0}" == 1 ]]; then echo "qwen4-$QWEN4_PROFILE"
            else echo "stock"; fi
        )
    }
    for pair in 8:inkling-16gb-32768-k8v4 11:inkling-16gb-32768-k8v4 12:qwen4-12gb-ram16 16:qwen4-12gb-ram16 \
                24:qwen4-12gb-ram16 27:qwen4-12gb-ram16 28:inkling-32gb-65536-k8v8 32:inkling-32gb-65536-k8v8 \
                64:inkling-32gb-65536-k8v8 128:inkling-32gb-65536-k8v8; do
        r="${pair%%:*}"; want="${pair#*:}"; got="$(installer "$CARD" 12288 "$r")"
        [[ "$got" == "$want" ]] && ok "install 3060 @ $r GiB -> $want" || bad "install 3060 @ $r GiB: got $got, want $want"
    done
fi

# 4. The exclusion only hits the 3060 12 GB: a 3060 Ti, an 8 GB 3060 and other 12 GB cards follow normal rows.
for c in "NVIDIA GeForce RTX 3060 Ti,8192,30,8gb-ram32/1" "NVIDIA GeForce RTX 3060,8192,30,8gb-ram32/1" \
         "NVIDIA GeForce RTX 4070,12282,30,12gb-ram32/1" "NVIDIA GeForce RTX 3080,12288,62,12gb-ram64/1" \
         "NVIDIA GeForce RTX 4060 Ti,16380,30,12gb-ram32/1"; do
    IFS=, read -r n v r want <<<"$c"; got="$(selector "$n" "$v" "$r")"
    [[ "$got" == "$want" ]] && ok "selector $n $v MiB @ $r GiB -> $want" || bad "selector $n $v MiB @ $r GiB: got $got, want $want"
done

# 5. The selector rule and the detector rule agree on the same fixtures.
for c in "NVIDIA GeForce RTX 3060,12288" "NVIDIA GeForce RTX 3060,12036" "NVIDIA GeForce RTX 3060 Ti,8192" \
         "NVIDIA GeForce RTX 3060 Ti,12288" "NVIDIA GeForce RTX 3060Ti,12288" "NVIDIA GeForce RTX 3060 SUPER,12288" \
         "NVIDIA GeForce RTX 3060,8192" "NVIDIA GeForce RTX 3060 Laptop GPU,6144" "NVIDIA RTX3060,12288" \
         "NVIDIA GeForce RTX 4070,12282" "NVIDIA GeForce RTX 3060,14001"; do
    IFS=, read -r n v <<<"$c"
    sh_rule=0; RTX3060_GPU_QUERY="0, $n, $v" RTX3060_MEM_KB=33554432 bash "$REPO/scripts/rtx3060-12gb.sh" detect >/dev/null 2>&1 && sh_rule=1
    py_rule="$(python3 -c 'import sys; sys.path.insert(0, sys.argv[1]); import qwen4_select as q; print(int(q.is_rtx3060_12gb({"name": sys.argv[2], "vram_mib": int(sys.argv[3])})))' "$REPO/scripts" "$n" "$v")"
    [[ "$sh_rule" == "$py_rule" ]] && ok "rule agrees on '$n' $v MiB ($sh_rule)" || bad "rule mismatch on '$n' $v MiB: detector $sh_rule, selector $py_rule"
done

echo "$pass passed, $fail failed"
[[ $fail -eq 0 ]]

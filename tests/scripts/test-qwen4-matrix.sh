#!/usr/bin/env bash
# Qwen4 selector matrix: VRAM x RAM through the real qwen4.sh decide with mocked
# probes (no GPU, no network), plus table invariants: unique profile ids, at most
# one auto row matches any single-GPU box, valid statuses. RAM is reported GiB
# (MemTotal): a 32 GB box reports ~30, a 64 GB box ~62.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

export QWEN4_MOCK=1 QWEN4_MOCK_CPUFLAGS="avx avx2 fma f16c" QWEN4_MOCK_DISK_ROTATIONAL=0 QWEN4_MOCK_DISK_MBPS=1000
unset OPENMONO_QWEN4_PROFILE QWEN4_PROFILE_OVERRIDE

pick() { # vram_mib ram_gib cuda [name] -> profile id, or "llama"
    QWEN4_MOCK_GPUS="${4:-NVIDIA Test GPU},$1,8.6" QWEN4_MOCK_RAM_GIB="$2" QWEN4_MOCK_CUDA="$3" \
        bash "$REPO/scripts/qwen4.sh" decide 2>/dev/null | jq -r 'if .use_qwen4 then .profile_id else "llama" end'
}
expect() { # vram ram cuda want [name]
    local got; got="$(pick "$1" "$2" "$3" "${5:-}")"
    [[ "$got" == "$4" ]] && ok "$1 MiB / $2 GiB / CUDA $3 -> $4" || bad "$1 MiB / $2 GiB / CUDA $3: got $got, want $4"
}

# 8 GB class (7000-11999 MiB): tested floor of 28 GiB.
for r in 8 15 23 27; do expect 8192 "$r" 13.0 llama; done
for r in 28 30 46 55; do expect 8192 "$r" 13.0 8gb-ram32; done
expect 8192 56 13.0 8gb-ram64; expect 8192 62 13.0 8gb-ram64; expect 8192 128 13.0 8gb-ram128

# 12-19 GB class (non-3060 card): 12gb-ram16 at 12-27, gap rows above.
for v in 12282 16384; do
    expect "$v" 8 13.0 llama; expect "$v" 11 13.0 llama
    for r in 12 15 23 27; do expect "$v" "$r" 13.0 12gb-ram16; done
    for r in 28 30 31 46 55; do expect "$v" "$r" 13.0 12gb-ram32; done
    for r in 56 62 128; do expect "$v" "$r" 13.0 12gb-ram64; done
done

# 24 GB class and 48 GB class auto-route to Glimmer. Qwen4 rows stay opt-in.
for v in 24564 24576 32768 49152; do
    for r in 4 30 62 128; do expect "$v" "$r" 13.0 llama; done
done
got="$(QWEN4_MOCK_GPUS="NVIDIA Test GPU,24576,8.6" QWEN4_MOCK_RAM_GIB=30 QWEN4_MOCK_CUDA=13.0 OPENMONO_QWEN4_PROFILE=24gb-ram32 bash "$REPO/scripts/qwen4.sh" decide 2>/dev/null | jq -r '.profile_id')"
[[ "$got" == "24gb-ram32" ]] && ok "opt-in 24gb-ram32 still selects" || bad "opt-in 24gb-ram32: got $got"

# CUDA: 12.4 keeps the row (cuda12 package); 11.8 falls back.
expect 24576 30 12.4 llama
expect 24576 30 11.8 llama
expect 12282 30 11.8 llama

# Resident budget on the sub-28 row: min(16, max(2, RAM - 9)), same value in argv and Strata setup.
for pair in 4:2 8:2 16:7 24:15 27:16; do
    r="${pair%%:*}"; want="${pair#*:}"
    out="$(QWEN4_MOCK_GPUS="NVIDIA Test GPU,24576,8.6" QWEN4_MOCK_RAM_GIB="$r" QWEN4_MOCK_CUDA=13.0 OPENMONO_QWEN4_PROFILE=24gb-ram-low bash "$REPO/scripts/qwen4.sh" decide 2>/dev/null)"
    got="$(jq -r '[.server.resident_budget_gib, (.argv|index("--resident-budget-gib")) as $i | .argv[$i+1], (.strata_setup_args|index("--resident-budget-gib")) as $j | .strata_setup_args[$j+1]] | map(tostring) | join(",")' <<<"$out")"
    [[ "$got" == "$want,$want,$want" ]] && ok "resident budget at $r GiB = $want" || bad "resident budget at $r GiB: got $got, want $want"
done

# 24gb-ram32 (28-55 GiB) gets the same rule, 16 across the band; without it the engine's
# automatic budget loaded slowly or not at all under a 28 GiB or lower memory cap.
for r in 28 30 46 55; do
    out="$(QWEN4_MOCK_GPUS="NVIDIA Test GPU,24576,8.6" QWEN4_MOCK_RAM_GIB="$r" QWEN4_MOCK_CUDA=13.0 OPENMONO_QWEN4_PROFILE=24gb-ram32 bash "$REPO/scripts/qwen4.sh" decide 2>/dev/null)"
    got="$(jq -r '[.profile_id, .server.resident_budget_gib, (.argv|index("--resident-budget-gib")) as $i | .argv[$i+1], (.strata_setup_args|index("--resident-budget-gib")) as $j | .strata_setup_args[$j+1]] | map(tostring) | join(",")' <<<"$out")"
    [[ "$got" == "24gb-ram32,16,16,16" ]] && ok "24gb-ram32 resident budget at $r GiB = 16" || bad "24gb-ram32 resident budget at $r GiB: got $got"
done
# End to end: apply-config puts the budget into the config Strata's server runs,
# replacing whatever Strata's setup wrote.
tdir="$(mktemp -d)"
QWEN4_MOCK_GPUS="NVIDIA Test GPU,24576,8.6" QWEN4_MOCK_RAM_GIB=30 QWEN4_MOCK_CUDA=13.0 OPENMONO_QWEN4_PROFILE=24gb-ram32 bash "$REPO/scripts/qwen4.sh" decide >"$tdir/d.json" 2>/dev/null
printf '{"args":["--pack","p","--resident-budget-gib","4","--max-context","65536"]}' >"$tdir/cfg.json"
python3 "$REPO/scripts/qwen4_select.py" apply-config --config "$tdir/cfg.json" --decision "$tdir/d.json" >/dev/null 2>&1
got="$(jq -r '.args as $a | ($a|index("--resident-budget-gib")) as $i | ($a|index("--max-context")) as $m | "\($a[$i+1]),\($a[$m+1]),\([$a[]|select(.=="--resident-budget-gib")]|length)"' "$tdir/cfg.json" 2>/dev/null)"
[[ "$got" == "16,262144,1" ]] && ok "apply-config writes --resident-budget-gib 16 for 24gb-ram32" || bad "apply-config 24gb-ram32: got $got"
rm -rf "$tdir"

# Draft layer: Strata 0.2.28+ skips it for files already on disk unless asked by name,
# so every row with a spec asks for --mtp on (24gb-ram32 too, measured on at spec 4).
for case in "24576:64:24gb-ram64:on" "24576:30:24gb-ram32:on" "24576:16:24gb-ram-low:on" "8192:30:8gb-ram32:on" "12288:16:12gb-ram16:on"; do
    IFS=: read -r v r want_id want_mtp <<<"$case"
    out="$(QWEN4_MOCK_GPUS="NVIDIA Test GPU,$v,8.6" QWEN4_MOCK_RAM_GIB="$r" QWEN4_MOCK_CUDA=13.0 OPENMONO_QWEN4_PROFILE="$want_id" bash "$REPO/scripts/qwen4.sh" decide 2>/dev/null)"
    got="$(jq -r '[.profile_id, ((.strata_setup_args|index("--mtp")) as $m | .strata_setup_args[$m+1])] | map(tostring) | join(",")' <<<"$out")"
    [[ "$got" == "$want_id,$want_mtp" ]] && ok "strata setup --mtp $want_mtp for $want_id" || bad "strata setup --mtp for $want_id: got $got"
done

# Table invariants.
inv="$(python3 - "$REPO/scripts" <<'PY'
import json, sys
sys.path.insert(0, sys.argv[1])
import qwen4_select as q
table = json.load(open(sys.argv[1] + "/qwen4-profiles.json"))
rows = table["profiles"]
errs = []
ids = [r["id"] for r in rows]
dups = sorted({i for i in ids if ids.count(i) > 1})
if dups:
    errs.append("duplicate ids: " + ",".join(dups))
for r in rows:
    if r.get("status") not in ("tested", "untested, estimated", "specified"):
        errs.append(f"{r['id']}: bad status {r.get('status')!r}")
    if r.get("status") == "tested" and "ested" not in str(r.get("summary") or ""):
        errs.append(f"{r['id']}: tested row without a measurement note")
auto = [r for r in rows if r.get("auto") is not False]
for name in ("NVIDIA Test GPU", "NVIDIA GeForce RTX 3060"):
    for vram in (6144, 8192, 11999, 12000, 12288, 16384, 19999, 20000, 24576, 32768, 43999, 44000, 49152, 65536, 81920):
        for ram in range(0, 300):
            hw = {"ram_gib": ram, "cpu_flags": ["avx", "avx2"], "amd_igpu": False}
            gpus = [{"name": name, "vram_mib": vram}]
            hits = [r["id"] for r in auto if q.profile_matches(r, hw, gpus)]
            if len(hits) > 1:
                errs.append(f"overlap {name} {vram} MiB {ram} GiB: {hits}")
                break
print("\n".join(errs) if errs else "OK")
PY
)"
[[ "$inv" == "OK" ]] && ok "table invariants (unique ids, no overlapping auto rows, valid statuses)" || bad "table invariants: $inv"

echo "$pass passed, $fail failed"
[[ $fail -eq 0 ]]

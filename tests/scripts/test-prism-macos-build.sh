#!/usr/bin/env bash
# scripts/lib/prism.sh build_prism_macos + prism_fetch_ui: the native Prism
# build embeds the web UI pinned next to the fork ref (fetched, sha256-checked
# and placed in tools/ui/dist before cmake), instead of letting the fork pick
# "b<commit count>" / "latest" from the HF bucket. Only when the UI cannot be
# fetched (or a custom ref has no UI pin) does it build API-only, with a
# warning. Self-contained: git/cmake/curl/uname/xcode-select are stubbed.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
t_ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
t_bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT
export HOME="$T/home"; mkdir -p "$HOME/.openmono"
export OPENMONO_LOG_FILE="$T/log"; : > "$OPENMONO_LOG_FILE"
export OPENMONO_VERBOSE=0 TMPDIR="$T"
export OPENMONO_PRISM_SRC="$T/src"
CALLS="$T/calls"
source "$REPO/scripts/lib/log.sh" >/dev/null 2>&1 || true
info() { :; }; detail() { :; }; ok() { echo "ok: $*" >> "$T/msgs"; }
warn() { echo "warn: $*" >> "$T/msgs"; }; err() { echo "err: $*" >> "$T/msgs"; }; show_log_tail() { :; }
# shellcheck source=../../scripts/lib/prism.sh
source "$REPO/scripts/lib/prism.sh"

# UI archives: the layout the pinned fork's llama-ui-embed accepts, and the
# newer upstream layout that it rejects.
mk_ui() {  # <name> old|new
    local d="$T/ui-$1"; mkdir -p "$d/_app/immutable/assets"
    echo '<html>' > "$d/index.html"; echo '{}' > "$d/manifest.webmanifest"; echo '{}' > "$d/build.json"
    echo '{}' > "$d/_app/version.json"
    if [[ "$2" == old ]]; then
        echo x > "$d/sw.js"; echo x > "$d/_app/immutable/bundle.AbC123.js"
        echo x > "$d/_app/immutable/assets/bundle.DeF456.css"; echo x > "$d/workbox-0011aabb.js"
    else
        echo x > "$d/service-worker.js"; echo x > "$d/_app/immutable/entry.XyZ.js"
    fi
    tar -czf "$T/$1.tar.gz" -C "$d" .
}
mk_ui good old; mk_ui newlayout new
sha() { (shasum -a 256 "$1" 2>/dev/null || sha256sum "$1") | cut -d' ' -f1; }

uname() { case "${1:-}" in -s) echo Darwin ;; -m) echo arm64 ;; *) command uname "$@" ;; esac; }
xcode-select() { return 0; }
sysctl() { echo 4; }
git() { if [[ "$1" == "clone" ]]; then mkdir -p "${@: -1}"; return 0; fi; return 1; }
# curl stub: serves $UI_SERVE for dist.tar.gz (or fails when UI_SERVE=fail).
curl() {
    local out="" url="" a
    while [[ $# -gt 0 ]]; do
        case "$1" in -o) out="$2"; shift 2 ;; --retry|--connect-timeout|--max-time) shift 2 ;; -*) shift ;; *) url="$1"; shift ;; esac
    done
    echo "curl $url" >> "$CALLS"
    [[ "$UI_SERVE" == fail ]] && return 22
    case "$url" in
        *dist.tar.gz.sha256*) sha "$T/$UI_SERVE.tar.gz" ;;
        *dist.tar.gz*) cp "$T/$UI_SERVE.tar.gz" "$out" ;;
    esac
}
# cmake stub: records invocations; "builds" llama-server. With the UI on, it
# fails like llama-ui-embed would unless tools/ui/dist has the old layout.
cmake() {
    echo "cmake $*" >> "$CALLS"
    if [[ "$1" == "-S" ]]; then
        [[ " $* " == *" -DLLAMA_BUILD_UI=OFF "* ]] && echo off > "$T/uimode" || echo on > "$T/uimode"
        return 0
    fi
    if [[ "$(cat "$T/uimode")" == on ]]; then
        [[ -n "$(find "$OPENMONO_PRISM_SRC/tools/ui/dist" -name 'bundle*.js' 2>/dev/null)" ]] || return 1
    fi
    mkdir -p "$OPENMONO_PRISM_SRC/build/bin"
    printf '#!/bin/sh\n' > "$OPENMONO_PRISM_SRC/build/bin/llama-server"; chmod +x "$OPENMONO_PRISM_SRC/build/bin/llama-server"
}
reset() { rm -rf "$OPENMONO_PRISM_SRC" "$CALLS" "$T/msgs"; unset OPENMONO_PRISM_UI_SHA256 OPENMONO_PRISM_UI_VERSION OPENMONO_PRISM_REF; }
cfg() { grep -m1 'cmake -S' "$CALLS"; }

# pin sanity
[[ "$PRISM_UI_VERSION_DEFAULT" =~ ^b[0-9]+$ ]] && t_ok "UI pin is an upstream build ($PRISM_UI_VERSION_DEFAULT)" || t_bad "bad UI pin"
[[ "$PRISM_UI_SHA256_DEFAULT" =~ ^[0-9a-f]{64}$ ]] && t_ok "UI pin has a sha256" || t_bad "UI pin sha256 missing"
reset; [[ "$(prism_ui_version)" == "$PRISM_UI_VERSION_DEFAULT" ]] && t_ok "default ref uses the pinned UI" || t_bad "default ref UI: $(prism_ui_version)"
OPENMONO_PRISM_REF=prism-b9999-abcdef0; [[ -z "$(prism_ui_version)" ]] && t_ok "custom ref has no implicit UI pin" || t_bad "custom ref got $(prism_ui_version)"; unset OPENMONO_PRISM_REF

# 1. pinned UI fetched, verified and embedded (UI stays on)
reset; UI_SERVE=good; export OPENMONO_PRISM_UI_SHA256="$(sha "$T/good.tar.gz")"
build_prism_macos; rc=$?
[[ $rc -eq 0 ]] && t_ok "build with the pinned UI succeeds" || t_bad "build rc=$rc"
grep -q "curl .*/$PRISM_UI_VERSION_DEFAULT/dist.tar.gz" "$CALLS" && t_ok "fetches the pinned UI version (not b1/latest)" || t_bad "wrong UI url: $(grep curl "$CALLS")"
[[ -f "$OPENMONO_PRISM_SRC/tools/ui/dist/index.html" && -f "$OPENMONO_PRISM_SRC/tools/ui/dist/sw.js" ]] && t_ok "UI installed in tools/ui/dist" || t_bad "tools/ui/dist missing"
[[ "$(cfg)" != *"LLAMA_BUILD_UI=OFF"* ]] && t_ok "UI not disabled" || t_bad "UI disabled: $(cfg)"
grep -q "Web UI $PRISM_UI_VERSION_DEFAULT fetched and verified" "$T/msgs" && t_ok "reports the verified UI" || t_bad "no UI message"

# 2. checksum mismatch -> API-only with a clear warning
reset; UI_SERVE=good; export OPENMONO_PRISM_UI_SHA256="$(printf '0%.0s' {1..64})"
build_prism_macos; rc=$?
[[ $rc -eq 0 ]] && t_ok "checksum mismatch still builds" || t_bad "rc=$rc"
grep -q "checksum mismatch" "$T/msgs" && t_ok "checksum mismatch reported" || t_bad "no checksum warning"
[[ "$(cfg)" == *"-DLLAMA_BUILD_UI=OFF"* && "$(cfg)" == *"-DLLAMA_USE_PREBUILT_UI=OFF"* ]] && t_ok "falls back to UI off (no HF/latest lookup)" || t_bad "flags: $(cfg)"
[[ ! -e "$OPENMONO_PRISM_SRC/tools/ui/dist" ]] && t_ok "no unverified UI left in tools/ui/dist" || t_bad "unverified dist left"

# 3. a UI with the newer upstream layout is rejected before cmake
reset; UI_SERVE=newlayout; export OPENMONO_PRISM_UI_SHA256="$(sha "$T/newlayout.tar.gz")"
build_prism_macos; rc=$?
[[ $rc -eq 0 ]] && grep -q "does not match this fork's layout" "$T/msgs" && t_ok "new-layout UI rejected, build continues" || t_bad "new layout: rc=$rc"
[[ "$(cfg)" == *"-DLLAMA_BUILD_UI=OFF"* ]] && t_ok "...API-only" || t_bad "flags: $(cfg)"

# 4. download fails -> API-only with a clear warning
reset; UI_SERVE=fail
build_prism_macos; rc=$?
[[ $rc -eq 0 ]] && t_ok "unreachable UI still builds" || t_bad "rc=$rc"
grep -q "could not be fetched — building llama-server WITHOUT its web UI" "$T/msgs" && t_ok "clear fallback message" || t_bad "no fallback message: $(cat "$T/msgs")"

# 5. custom ref with its own UI pin (sha from the bucket's .sha256)
reset; UI_SERVE=good; export OPENMONO_PRISM_REF=prism-b9999-abcdef0 OPENMONO_PRISM_UI_VERSION=b9000
build_prism_macos; rc=$?
grep -q "curl .*/b9000/dist.tar.gz.sha256" "$CALLS" && [[ -f "$OPENMONO_PRISM_SRC/tools/ui/dist/index.html" ]] && t_ok "custom UI pin verified against the bucket sha256" || t_bad "custom UI pin"

# 6. custom ref without a UI pin -> API-only, says how to pin
reset; UI_SERVE=good; export OPENMONO_PRISM_REF=prism-b9999-abcdef0
build_prism_macos; rc=$?
grep -q "OPENMONO_PRISM_UI_VERSION" "$T/msgs" && [[ "$(cfg)" == *"-DLLAMA_BUILD_UI=OFF"* ]] && ! grep -q '^curl' "$CALLS" && t_ok "unpinned custom ref: API-only, explains the pin, no download" || t_bad "unpinned custom ref"

# 7. a genuine build failure is still a failure
reset; UI_SERVE=good; export OPENMONO_PRISM_UI_SHA256="$(sha "$T/good.tar.gz")"
cmake() { echo "cmake $*" >> "$CALLS"; [[ "$1" == "-S" ]]; }
build_prism_macos; rc=$?
[[ $rc -ne 0 ]] && grep -q "Prism fork build failed" "$T/msgs" && t_ok "build failure reported" || t_bad "build failure swallowed"

echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]] || exit 1

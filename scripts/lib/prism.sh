#!/usr/bin/env bash
# ──────────────────────────────────────────────────────────────────────────────
# OpenMono.ai — Prism (Ternary Bonsai 2 27B) helpers
#
# Sourced by scripts/install.sh (Linux). Do not execute directly.
#
# The stock ghcr.io/ggml-org/llama.cpp images REJECT the Bonsai ternary
# packings (PQ2_0 / PTQ1_0) as unknown types — and silently produce garbage
# if forced through a Q2_0 path (no Hadamard activation runtime). Bonsai
# requires the PrismML-Eng/llama.cpp fork:
#   https://github.com/PrismML-Eng/llama.cpp
#
# On Linux we ship that fork as prebuilt Docker images on Docker Hub
# (one per backend — Bonsai runs on both paths now):
#   startuphakk/prism-llama.cpp_cuda    NVIDIA/CUDA   (GPU_MODE=1)
#   startuphakk/prism-llama.cpp_vulkan  AMD iGPU      (AMD_IGPU_MODE=1, 7940HS)
# Fetched with a plain `docker pull` — no CDN tarball, no `docker load`.
# NOTE: there is no CPU tarball/image and no macOS story — Bonsai install is
# gated to GPU_MODE=1 or AMD_IGPU_MODE=1.
# ──────────────────────────────────────────────────────────────────────────────

# Canonical defaults. Override via env:
#   OPENMONO_PRISM_IMAGE_CUDA    CUDA image ref (NVIDIA path)
#   OPENMONO_PRISM_IMAGE_VULKAN  Vulkan image ref (7940HS iGPU path)
#   OPENMONO_PRISM_IMAGE         legacy single-ref override (wins over both when set)
#   OPENMONO_PRISM_CDN_URL       DEPRECATED (CDN tarball path removed) — ignored
PRISM_IMAGE_CUDA_DEFAULT="startuphakk/prism-llama.cpp_cuda:latest"
PRISM_IMAGE_VULKAN_DEFAULT="startuphakk/prism-llama.cpp_vulkan:latest"

# Bonsai model files (verified against the HF repo file list).
PRISM_HF_BASE="https://huggingface.co/prism-ml/Ternary-Bonsai-2-27B-gguf/resolve/main"
PRISM_MODEL_PQ2_NAME="Ternary-Bonsai-2-27B-PQ2_0.gguf"    # 7.21 GB — faster decode on Hopper/Blackwell, faster PP everywhere
PRISM_MODEL_PTQ1_NAME="Ternary-Bonsai-2-27B-PTQ1_0.gguf"  # 5.95 GB — faster decode on Ada/L4, pick when VRAM is tightest
PRISM_MMPROJ_NAME="Ternary-Bonsai-2-27B-mmproj-Q8_0.gguf" # ~0.63 GB vision tower (Q8_0), optional

# Bonsai (Prism) model selection. Arg $1: pq2 (default) or ptq1.
# Sets MODEL_NAME/MODEL_URL/MODEL_ACCURACY/MODEL_MMPROJ/MODEL_MMPROJ_URL/
# MODEL_ALIAS/_MODEL_LABEL and IS_BONSAI=1. Shared by the Linux and macOS
# installers — no OS-specific logic here.
# PQ2_0 (7.21GB): faster decode on Hopper/Blackwell/A100, faster PP everywhere,
#   the pack measured on Apple Silicon — default when memory allows.
# PTQ1_0 (5.95GB): faster decode on Ada/L4, smallest footprint — pick on 8GB cards.
select_bonsai_model() {
    local quant="${1:-pq2}"
    if [ "$quant" = "ptq1" ]; then
        MODEL_NAME="$PRISM_MODEL_PTQ1_NAME"
        MODEL_URL="$PRISM_HF_BASE/$PRISM_MODEL_PTQ1_NAME"
        MODEL_ACCURACY="bonsai-ptq1"
        _MODEL_LABEL="Ternary-Bonsai-2-27B-PTQ1_0 (~5.9GB) [tightest memory]"
    else
        MODEL_NAME="$PRISM_MODEL_PQ2_NAME"
        MODEL_URL="$PRISM_HF_BASE/$PRISM_MODEL_PQ2_NAME"
        MODEL_ACCURACY="bonsai-pq2"
        _MODEL_LABEL="Ternary-Bonsai-2-27B-PQ2_0 (~7.2GB) [recommended]"
    fi
    MODEL_MMPROJ="$PRISM_MMPROJ_NAME"
    MODEL_MMPROJ_URL="$PRISM_HF_BASE/$PRISM_MMPROJ_NAME"
    MODEL_ALIAS="${MODEL_NAME%.gguf}"
    IS_BONSAI=1
}

# Context presets for Bonsai. The backbone supports 262K, but KV cache is what
# eats VRAM — on small cards keep this conservative. Quickstart uses -c 32768.
# Validated: PQ2_0 + q4 KV @ 98304 ctx rests at ~9GB on a 12GB RTX 3060
# (~19KB/token KV) — presets below extrapolate linearly from that datapoint.
CTX_BONSAI_24G=196608
CTX_BONSAI_16G=131072
CTX_BONSAI_12G=98304
CTX_BONSAI_8G=32768

prism_image_cuda()   { echo "${OPENMONO_PRISM_IMAGE_CUDA:-$PRISM_IMAGE_CUDA_DEFAULT}"; }
prism_image_vulkan() { echo "${OPENMONO_PRISM_IMAGE_VULKAN:-$PRISM_IMAGE_VULKAN_DEFAULT}"; }

# prism_image_ref [backend] — image ref for the requested backend
# (cuda|vulkan, default cuda). OPENMONO_PRISM_IMAGE wins when set (legacy
# single-ref override); otherwise the per-backend ref is returned.
prism_image_ref() {
    if [[ -n "${OPENMONO_PRISM_IMAGE:-}" ]]; then
        echo "$OPENMONO_PRISM_IMAGE"
        return 0
    fi
    case "${1:-cuda}" in
        vulkan) prism_image_vulkan ;;
        *)      prism_image_cuda ;;
    esac
}

# prism_backend — cuda when GPU_MODE=1, vulkan when AMD_IGPU_MODE=1, else cuda.
prism_backend() {
    if [[ "${AMD_IGPU_MODE:-0}" = "1" && "${GPU_MODE:-0}" != "1" ]]; then
        echo "vulkan"
    else
        echo "cuda"
    fi
}

# prism_image_available [backend] — true if the backend's image ref is
# already in the local daemon.
prism_image_available() {
    docker image inspect "$(prism_image_ref "${1:-}")" &>/dev/null 2>&1
}

# pull_prism_image [backend] — `docker pull` the backend's Prism image from
# Docker Hub. Idempotent: skips when the image ref already exists locally,
# unless OPENMONO_PRISM_FORCE_PULL=1. Returns non-zero on failure.
pull_prism_image() {
    local backend; backend="${1:-$(prism_backend)}"
    if [[ "$(uname -s)" != "Linux" ]]; then
        err "pull_prism_image: Linux-only for now (native Metal build needed on macOS — see prism.sh notes)"
        return 1
    fi
    command -v docker &>/dev/null || { err "pull_prism_image: docker not found"; return 1; }

    local ref; ref="$(prism_image_ref "$backend")"
    if prism_image_available "$backend" && [[ "${OPENMONO_PRISM_FORCE_PULL:-0}" != "1" ]]; then
        ok "Prism image already present ($ref) — skipping pull"
        return 0
    fi

    info "Pulling Prism llama.cpp image ($backend) from Docker Hub..."
    detail "Image: $ref"

    if ! run_live docker pull "$ref"; then
        err "docker pull failed for $ref"
        err "Check network/Docker Hub access, or pin another ref:"
        err "  OPENMONO_PRISM_IMAGE_CUDA=<ref>  (NVIDIA path)"
        err "  OPENMONO_PRISM_IMAGE_VULKAN=<ref>  (7940HS iGPU path)"
        return 1
    fi

    if ! prism_image_available "$backend"; then
        warn "docker pull succeeded but '$ref' not found in local images."
        err "Set the ref explicitly: OPENMONO_PRISM_IMAGE_<CUDA|VULKAN>=<repo:tag> openmono setup"
        return 1
    fi

    ok "Prism image ready ($ref)"
}

# pull_img_from_cdn — DEPRECATED alias (CDN tarball path removed). Maps to
# pull_prism_image so old callers/envs keep working: an explicit
# OPENMONO_PRISM_IMAGE still wins inside prism_image_ref().
pull_img_from_cdn() {
    warn "pull_img_from_cdn is deprecated — the CDN tarball is gone, pulling from Docker Hub instead"
    pull_prism_image "${1:-$(prism_backend)}"
}

# ── macOS native (Metal) build ────────────────────────────────────────────────
# No prebuilt macOS image exists (and a curl'd tarball would trip Gatekeeper
# quarantine anyway). Instead we clone the fork and build on-machine: the
# installer already mandates cmake + Xcode CLT on inference-capable Macs,
# inference is arm64-only, and Metal is the default backend — no flags.
#
# Binaries live OUTSIDE the repo at ~/.openmono/prism-llama.cpp so
# `openmono upgrade` (git pull) never touches them. The path is recorded in
# ~/.openmono/settings.json (.inference.binary) and preferred by
# scripts/macos/inference.sh; the brew stock binary stays for the Qwen path.

PRISM_GIT_URL="https://github.com/PrismML-Eng/llama.cpp"
# Pinned fork tag (deterministic builds). Override with OPENMONO_PRISM_REF.
# Known-good tags look like prism-b10772-e8fd209 (prism-<upstream#>-<sha>).
PRISM_GIT_REF_DEFAULT="prism-b10772-e8fd209"

prism_git_ref()   { echo "${OPENMONO_PRISM_REF:-$PRISM_GIT_REF_DEFAULT}"; }
prism_macos_src() { echo "${OPENMONO_PRISM_SRC:-$HOME/.openmono/prism-llama.cpp}"; }
prism_macos_bin() { echo "$(prism_macos_src)/build/bin/llama-server"; }
prism_macos_cli() { echo "$(prism_macos_src)/build/bin/llama-cli"; }

prism_binary_available() {
    [[ -x "$(prism_macos_bin)" ]]
}

# ── Web UI pin ────────────────────────────────────────────────────────────────
# llama-server embeds a web UI at build time. Without npm the fork's
# scripts/ui-assets.cmake downloads a prebuilt dist.tar.gz from the HF bucket
# ggml-org/llama-ui, version "b<git commit count>". That number is wrong for
# this fork in two ways: our shallow clone counts 1 commit ("b1"), and even a
# full clone counts the fork's own commits (10772), not the upstream build its
# UI comes from. Both versions are missing from the bucket, so the script falls
# back to "latest" — the current upstream UI, whose file layout changed at
# upstream b12538 and no longer passes the fork's llama-ui-embed checks
# ("missing bundle[hash].js").
#
# The pinned fork ref carries upstream tools/ui unchanged from b10615 (its
# merge base), so we pin that UI build and its sha256 next to the fork ref,
# fetch it ourselves and place it in tools/ui/dist, which ui-assets.cmake
# embeds first (no npm, no HF lookup, no "latest" fallback).
# Bump PRISM_UI_VERSION_DEFAULT/PRISM_UI_SHA256_DEFAULT together with
# PRISM_GIT_REF_DEFAULT: the UI build is the upstream b<N> whose tools/ui tree
# matches the fork's (git rev-parse <tag>:tools/ui).
PRISM_UI_BUCKET_URL="https://huggingface.co/buckets/ggml-org/llama-ui/resolve"
PRISM_UI_VERSION_DEFAULT="b10615"
PRISM_UI_SHA256_DEFAULT="6b50292d19d8c9c8fc6042ee9b9b21db2d7885956a751b9a63f83dead35b3954"

# UI build for the ref being built: OPENMONO_PRISM_UI_VERSION wins; the default
# pin applies only to the default fork ref (a custom ref needs its own).
prism_ui_version() {
    if [[ -n "${OPENMONO_PRISM_UI_VERSION:-}" ]]; then
        echo "$OPENMONO_PRISM_UI_VERSION"
    elif [[ "$(prism_git_ref)" == "$PRISM_GIT_REF_DEFAULT" ]]; then
        echo "$PRISM_UI_VERSION_DEFAULT"
    fi
}
# Expected sha256: OPENMONO_PRISM_UI_SHA256, else the pinned one for the pinned
# version, else empty (then the bucket's own .sha256 is used).
prism_ui_sha256() {
    if [[ -n "${OPENMONO_PRISM_UI_SHA256:-}" ]]; then
        echo "$OPENMONO_PRISM_UI_SHA256"
    elif [[ "$(prism_ui_version)" == "$PRISM_UI_VERSION_DEFAULT" ]]; then
        echo "$PRISM_UI_SHA256_DEFAULT"
    fi
}

_prism_sha256() {
    if command -v shasum &>/dev/null; then shasum -a 256 "$1" | cut -d' ' -f1
    else sha256sum "$1" | cut -d' ' -f1; fi
}

# prism_fetch_ui <src> — download the pinned UI build, verify its sha256 and
# the assets llama-ui-embed requires, and install it as <src>/tools/ui/dist.
# Returns 1 (leaving no dist behind) when it cannot.
prism_fetch_ui() {
    local src="$1" ver sha url tmp got
    ver="$(prism_ui_version)"
    [[ -n "$ver" ]] || return 1
    [[ "$ver" =~ ^[A-Za-z0-9._-]+$ ]] || { err "invalid web UI version: $ver"; return 1; }
    url="${OPENMONO_PRISM_UI_URL:-$PRISM_UI_BUCKET_URL}/$ver/dist.tar.gz"
    tmp="$(mktemp -d "${TMPDIR:-/tmp}/prism-ui.XXXXXX")" || return 1
    if ! curl -fsSL --retry 3 --connect-timeout 15 --max-time 300 -o "$tmp/dist.tar.gz" "$url?download=true" 2>>"$OPENMONO_LOG_FILE"; then
        warn "Could not download the web UI ($ver) from $url"
        rm -rf "$tmp"; return 1
    fi
    sha="$(prism_ui_sha256)"
    if [[ -z "$sha" ]]; then
        sha="$(curl -fsSL --retry 3 --max-time 30 "$url.sha256?download=true" 2>/dev/null | grep -oE '^[0-9a-fA-F]{64}' | tr '[:upper:]' '[:lower:]' || true)"
    fi
    got="$(_prism_sha256 "$tmp/dist.tar.gz")"
    if [[ -z "$sha" || "$got" != "$sha" ]]; then
        warn "Web UI ($ver) checksum mismatch — expected ${sha:-<none>}, got $got"
        rm -rf "$tmp"; return 1
    fi
    mkdir -p "$tmp/dist"
    if ! tar -xzf "$tmp/dist.tar.gz" -C "$tmp/dist" 2>>"$OPENMONO_LOG_FILE"; then
        warn "Web UI ($ver) archive could not be extracted"
        rm -rf "$tmp"; return 1
    fi
    # Same required set as the fork's tools/ui/embed.cpp.
    local f missing=""
    for f in index.html manifest.webmanifest sw.js build.json version.json; do
        [[ -n "$(find "$tmp/dist" -name "$f" -type f -print -quit)" ]] || missing="$missing $f"
    done
    [[ -n "$(find "$tmp/dist" -name 'bundle*.js'  -type f -print -quit)" ]] || missing="$missing bundle[hash].js"
    [[ -n "$(find "$tmp/dist" -name 'bundle*.css' -type f -print -quit)" ]] || missing="$missing bundle[hash].css"
    [[ -n "$(find "$tmp/dist" -name 'workbox*.js' -type f -print -quit)" ]] || missing="$missing workbox[hash].js"
    if [[ -n "$missing" ]]; then
        warn "Web UI ($ver) does not match this fork's layout (missing:$missing)"
        rm -rf "$tmp"; return 1
    fi
    rm -rf "$src/tools/ui/dist"
    mkdir -p "$src/tools/ui"
    mv "$tmp/dist" "$src/tools/ui/dist"
    rm -rf "$tmp"
    return 0
}

# build_prism_macos — shallow-clone the pinned fork ref and build
# llama-server + llama-cli with the default (Metal) backend.
# Idempotent: skips when the binary exists and the checkout matches the
# pinned ref, unless OPENMONO_PRISM_FORCE_BUILD=1.
build_prism_macos() {
    if [[ "$(uname -s)" != "Darwin" || "$(uname -m)" != "arm64" ]]; then
        err "build_prism_macos: Apple Silicon (arm64) Macs only"
        return 1
    fi
    command -v git &>/dev/null   || { err "build_prism_macos: git not found"; return 1; }
    command -v cmake &>/dev/null || { err "build_prism_macos: cmake not found (run install_prereqs_macos.sh)"; return 1; }
    xcode-select -p &>/dev/null  || { err "build_prism_macos: Xcode CLT missing (run install_prereqs_macos.sh)"; return 1; }

    local src ref; src="$(prism_macos_src)"; ref="$(prism_git_ref)"
    info "Prism fork pinned to: $ref"
    info "To update the pin: OPENMONO_PRISM_REF=<tag> openmono setup  (tags: git ls-remote --tags $PRISM_GIT_URL)"
    if prism_binary_available && [[ "${OPENMONO_PRISM_FORCE_BUILD:-0}" != "1" ]]; then
        if [[ "$(git -C "$src" describe --tags --exact-match 2>/dev/null || echo '')" == "$ref" ]]; then
            ok "Prism llama-server already built ($ref) — skipping rebuild"
            detail "$(prism_macos_bin)"
            # Write-after-install: record the actual built ref in the box file.
            if command -v vp_box_record_installed &>/dev/null; then
                vp_box_record_installed llama "$(git -C "$src" describe --tags 2>/dev/null || echo "$ref")"
            fi
            return 0
        fi
        info "Existing Prism build is not $ref — rebuilding..."
        rm -rf "$src"
    fi

    info "Cloning Prism llama.cpp ($ref) — shallow, one-time cost..."
    detail "$PRISM_GIT_URL → $src"
    rm -rf "$src"
    if ! run git clone --depth 1 --branch "$ref" "$PRISM_GIT_URL" "$src"; then
        err "git clone of $PRISM_GIT_URL@$ref failed"
        err "Check network, or pin another ref: OPENMONO_PRISM_REF=<tag> openmono setup"
        return 1
    fi

    info "Building llama-server + llama-cli (Metal default, $(sysctl -n hw.ncpu 2>/dev/null || echo 4) jobs)..."
    info "This takes ~5–10 min on Apple Silicon — same phase as the model download."
    # Web UI: install the pinned prebuilt UI into tools/ui/dist (see the pin
    # notes above). Only when it cannot be fetched at all, build API-only.
    local -a cmake_args=()
    local ui_ver; ui_ver="$(prism_ui_version)"
    if [[ -z "$ui_ver" ]]; then
        warn "No web UI pinned for OPENMONO_PRISM_REF=$ref — building llama-server without its web UI."
        warn "Set OPENMONO_PRISM_UI_VERSION=b<N> (the upstream build whose tools/ui the fork carries) to embed it."
        cmake_args=(-DLLAMA_BUILD_UI=OFF -DLLAMA_USE_PREBUILT_UI=OFF)
    elif prism_fetch_ui "$src"; then
        ok "Web UI $ui_ver fetched and verified (sha256) — embedding it"
    else
        warn "The pinned web UI ($ui_ver) could not be fetched — building llama-server WITHOUT its web UI."
        warn "OpenMono only needs the API; to add the UI later: OPENMONO_PRISM_FORCE_BUILD=1 openmono setup"
        cmake_args=(-DLLAMA_BUILD_UI=OFF -DLLAMA_USE_PREBUILT_UI=OFF)
    fi
    local _built=0
    if run cmake -S "$src" -B "$src/build" ${cmake_args[@]+"${cmake_args[@]}"} \
        && run_progress cmake --build "$src/build" -j --target llama-server llama-cli; then
        _built=1
    fi
    if [[ "$_built" != "1" ]]; then
        err "Prism fork build failed"
        show_log_tail 20
        err "Force a clean rebuild: OPENMONO_PRISM_FORCE_BUILD=1 openmono setup"
        err "Full build log: $OPENMONO_LOG_FILE"
        return 1
    fi

    prism_binary_available || { err "Build finished but $(prism_macos_bin) is missing"; return 1; }
    ok "Prism llama-server ready ($(prism_macos_bin))"
    # Write-after-install: record the actual built ref in the box file so
    # ~/.openmono/versions.json always shows what is really on the machine.
    # NOTE: must be an `if` block, not `cmd && cmd` — under `set -e` a failed
    # `command -v` in a trailing &&-list makes the whole function return 1,
    # which callers misreport as "build failed" even after a successful build.
    if command -v vp_box_record_installed &>/dev/null; then
        vp_box_record_installed llama "$(git -C "$src" describe --tags 2>/dev/null || echo "$ref")"
    fi
    return 0
}

# ── macOS native (Metal) notes ────────────────────────────────────────────────
# There is no prebuilt macOS image — Metal cannot run inside a Linux container
# anyway. The documented path is a native build of the Prism fork:
#
#   git clone https://github.com/PrismML-Eng/llama.cpp && cd llama.cpp
#   # web UI: put the pinned prebuilt UI in tools/ui/dist first (see prism_fetch_ui)
#   cmake -B build && cmake --build build -j --target llama-server llama-cli
#   # NOTE: drop -DGGML_CUDA=ON on macOS — Metal is the default backend.
#
# Whether the fork's custom ternary kernels compile/run cleanly under Metal on
# Apple Silicon is UNVERIFIED — the model card claims a Metal backend and shows
# Apple-Silicon throughput rows (M5 Max ~47 tok/s), but until someone builds
# and runs it locally, treat macOS+Bonsai as experimental. Linux+Docker is the
# supported path for now.

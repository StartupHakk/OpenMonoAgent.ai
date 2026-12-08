#!/usr/bin/env bash
# Setup-complete mode line. The installer exports STRATA_FLAVOR and, for Qwen4,
# QWEN4_MODEL_NAME. Flash-Next stays the line for a plain Strata install.

# om_setup_strata_mode_line [flavor] [model]
om_setup_strata_mode_line() {
    local flavor="${1:-}" model="${2:-}"
    case "$flavor" in
        qwen4-0.2.26)
            printf 'Strata (%s, host-native)\n' "${model:-Qwen4-35B-A3B}"
            ;;
        cli-0.2.22)
            printf 'Strata (Inkling 2 Mini, host-native)\n'
            ;;
        *)
            printf 'Strata (Qwen3.8-Flash-Next, host-native)\n'
            ;;
    esac
}

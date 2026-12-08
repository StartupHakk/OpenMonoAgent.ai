#!/usr/bin/env bash
# The setup-complete line names the model the installer selected.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
# shellcheck source=../../scripts/lib/setup-banner.sh
source "$REPO_DIR/scripts/lib/setup-banner.sh"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }
eq()  { if [[ "$2" == "$3" ]]; then ok "$1"; else bad "$1 (got '$3', want '$2')"; fi; }

eq "qwen4 names the selected model" "Strata (Qwen4-35B-A3B, host-native)" \
    "$(om_setup_strata_mode_line qwen4-0.2.26 "")"
eq "qwen4 uses an explicit model name" "Strata (Qwen4-Custom, host-native)" \
    "$(om_setup_strata_mode_line qwen4-0.2.26 Qwen4-Custom)"
eq "flash-next stays Flash-Next" "Strata (Qwen3.8-Flash-Next, host-native)" \
    "$(om_setup_strata_mode_line "" "")"
eq "inkling flavor is not Flash-Next" "Strata (Inkling 2 Mini, host-native)" \
    "$(om_setup_strata_mode_line cli-0.2.22 "")"
grep -q 'om_setup_strata_mode_line' "$REPO_DIR/openmono" \
    && ok "setup complete uses the mode line" || bad "setup complete uses the mode line"

echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]]

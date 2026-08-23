#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
N="${1:-50}"
cd "$ROOT"
# Deterministic semantic/lexical checks only need one gate per stress run.
python tests/schema-verify.py >/dev/null
python tests/csharp-lex-check.py >/dev/null
# Repeat suites that contain async/state-machine behavior and cross-file invariants.
for ((i=1;i<=N;i++)); do
  node tests/transport-core-tests.mjs >/dev/null
  node tests/extension-tests.mjs >/dev/null
  node tests/background-sim-tests.mjs >/dev/null
  node tests/server-static.mjs >/dev/null
  printf 'stress %d/%d PASS\r' "$i" "$N"
done
printf '\n=== SERVER STRESS %d/%d PASS ===\n' "$N" "$N"

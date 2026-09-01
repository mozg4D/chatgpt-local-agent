#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
node tests/transport-core-tests.mjs
node tests/extension-tests.mjs
node tests/background-sim-tests.mjs
node tests/auto-soak-tests.mjs
node tests/server-static.mjs
python tests/schema-verify.py
python tests/csharp-lex-check.py
if command -v dotnet >/dev/null 2>&1; then
  if dotnet --list-sdks | grep -q '^10\.0\.'; then
    dotnet build tests/Cla.Tests/Cla.Tests.csproj -c Release
    dotnet run --project tests/Cla.Tests/Cla.Tests.csproj -c Release --no-build
    dotnet build src/Cla.Worker/Cla.Worker.csproj -c Release
    dotnet build src/Cla.Supervisor/Cla.Supervisor.csproj -c Release
  else
    echo 'SKIP  native compile/runtime tests: .NET 10 SDK not installed in this environment'
  fi
else
  echo 'SKIP  native compile/runtime tests: dotnet not installed in this environment'
fi
echo '=== SERVER VERIFY PASS ==='

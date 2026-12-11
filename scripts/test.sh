#!/usr/bin/env bash
# Run local verification with installed dependencies, including Chromium.
set -euo pipefail
started=$SECONDS
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
cd "$root"
source scripts/unix-build-tools.sh
use_build_tools source --installed-only

if [[ ! -x source/ui/node_modules/.bin/vite ]]; then
  printf 'Install UI dependencies first: (cd source/ui && npm ci --ignore-scripts --no-audit --no-fund)\n' >&2
  exit 1
fi

# The opt-in web tests use intercepted fixture HTML, not public websites.
export DOTNET_CLI_TELEMETRY_OPTOUT=1 URD_TEST_LIVE_WEB=1
unset DOTNET_HOST_PATH
output=bin/LocalTests/
export URD_TEST_SERVER_ASSEMBLY="$root/source/tests/Urd.Backend.Tests/${output}Release/net10.0/Urd.Backend.Tests.dll"
logs=$(mktemp -d "${TMPDIR:-/tmp}/urd-tests.XXXXXXXX")
printf 'Test logs: %s\n' "$logs"

run() {
  local name=$1 began=$SECONDS result=0
  shift
  "$@" >"$logs/$name.log" 2>&1 || result=$?
  if (( result == 0 )); then
    printf 'PASS %-17s %3ss\n' "$name" "$((SECONDS - began))"
  else
    printf 'FAIL %-17s %3ss (exit %s; %s/%s.log)\n' "$name" "$((SECONDS - began))" "$result" "$logs" "$name" >&2
  fi
  return "$result"
}

jobs=()
start() {
  run "$@" &
  jobs+=("$!")
}

start ui-check npm --prefix source/ui run check
start ui-unit npm --prefix source/ui test
start vscode-unit npm --prefix source/vscode test
start host-fixtures node --test scripts/host-bootstrap.test.cjs scripts/windows-*.test.mjs
start release-fixtures bash scripts/test-release-fixtures.sh --no-restore

backend() (
  cd source || exit
  dotnet "$1" Urd.slnx --configuration Release --nologo -p:BaseOutputPath="$output" \
    '-p:DefaultItemExcludesInProjectFolder=bin/**' "${@:2}"
)

status=0
# The built backend stages the same UI bundle used by the real-server fixtures.
if run ui-build npm --prefix source/ui run build && run backend-build backend build --no-restore; then
  start backend-tests backend test --no-build
  start ui-chromium npm --prefix source/ui run test:browser
  start ui-integration npm --prefix source/ui run test:integration
else
  printf 'SKIP backend, Chromium and integration tests: build failed\n' >&2
  status=1
fi

for pid in "${jobs[@]}"; do
  wait "$pid" || status=1
done
printf 'Total: %ss\n' "$((SECONDS - started))"
exit "$status"

#!/usr/bin/env bash
# Run local verification with installed dependencies, including Chromium.
set -euo pipefail
readonly budget_seconds=60
# Linux uptime is monotonic and includes hundredths of a second.
read -r started _ < /proc/uptime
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
# These short-lived test processes rarely amortize dynamic profile collection and recompilation.
export DOTNET_TieredPGO=0
unset DOTNET_HOST_PATH
output=bin/LocalTests/
test_output="$root/source/tests/Urd.Backend.Tests/${output}Release/net10.0"
export URD_TEST_SERVER_ASSEMBLY="$test_output/Urd.Backend.Tests.dll"
# Reuse compiled JavaScript across Node workers, never test results or browser state.
export NODE_COMPILE_CACHE="$root/source/tests/Urd.Backend.Tests/${output}node-cache"
mkdir -p -- "$test_output"
exec 9>"$test_output/.runner.lock"
if ! flock -n 9; then
  printf 'A local test run already owns %s\n' "$test_output" >&2
  exit 1
fi
logs=$(mktemp -d "${TMPDIR:-/tmp}/urd-tests.XXXXXXXX")
printf 'Test logs: %s\n' "$logs"

run() {
  local name=$1 began=$SECONDS result=0
  shift
  # Build-server daemons must not inherit the runner lock.
  "$@" 9>&- >"$logs/$name.log" 2>&1 || result=$?
  local duration=$((SECONDS - began))
  printf '%d %s\n' "$duration" "$name" >>"$logs/stages"
  if [[ $name == ui-check ]]; then
    grep -m 10 '^UI warning: ' "$logs/$name.log" >&2 || true
  fi
  if (( result == 0 )); then
    printf 'PASS %-17s %3ss\n' "$name" "$duration"
  else
    printf 'FAIL %-17s %3ss (exit %s; %s/%s.log)\n' "$name" "$duration" "$result" "$logs" "$name" >&2
    if [[ $name == ui-* ]]; then
      grep -m 10 '^UI: ' "$logs/$name.log" >&2 || true
    fi
  fi
  return "$result"
}

jobs=()
start() {
  run "$@" &
  jobs+=("$!")
}

# The check script ends with tsc. Reuse its dependency graph and diagnostics for
# unchanged inputs; formatting, type-aware lint and the test suites still run.
# Limit Go worker contention with concurrent builds during type-aware lint and tsc.
start ui-check env GOMAXPROCS="${GOMAXPROCS:-2}" npm --prefix source/ui run check -- \
  --incremental --tsBuildInfoFile "$test_output/ui.tsbuildinfo"
start ui-unit npm --prefix source/ui test
start vscode-unit npm --prefix source/vscode test
start host-fixtures node --test scripts/host-bootstrap.test.cjs scripts/windows-*.test.mjs
start release-fixtures bash scripts/test-release-fixtures.sh --no-restore \
  -p:IncludeSourceRevisionInInformationalVersion=false -p:EnableSourceLink=false

build_backend() (
  cd source || exit
  # Keep Git revision changes alone from invalidating every local assembly and PDB.
  dotnet build Urd.slnx --configuration Release --nologo --no-restore -p:BaseOutputPath="$output" \
    -p:IntermediateOutputPath=obj/LocalTests/compiled/ \
    '-p:DefaultItemExcludesInProjectFolder="bin/**;obj/**"' -p:UrdCopyUiAssets=false \
    -p:IncludeSourceRevisionInInformationalVersion=false -p:EnableSourceLink=false
)

stage_ui() {
  rm -rf -- "$test_output/wwwroot" && cp -R -- "$logs/ui-dist" "$test_output/wwwroot"
}

# Build independently without touching the development bundle. The fixture
# server gets exactly this run's assets, after MSBuild finishes writing its output.
run ui-build npm --prefix source/ui run build -- --outDir "$logs/ui-dist" --emptyOutDir &
ui_build=$!
run backend-build build_backend &
backend_build=$!
status=0
wait "$ui_build" || status=1
wait "$backend_build" || status=1
if (( status == 0 )) && run stage-ui stage_ui; then
  start command-setup bash scripts/command-setup.test.sh "$root/source/hosting/server/${output}Release/net10.0"
  start command-lifecycle bash scripts/command-lifecycle.test.sh "$root/source/hosting/server/${output}Release/net10.0"
  start command-host bash scripts/command-host.test.sh "$root/source/hosting/server/${output}Release/net10.0"
  # Many independent collections wait on real I/O. Allow a second collection per
  # core without removing xUnit's bound on concurrent tests.
  # Avoid promoting short-lived test methods to a second JIT tier. The UI suites
  # share a test-server process, not profiles, ports or browser contexts.
  start backend-tests env DOTNET_TC_CallCounting=0 dotnet test "$URD_TEST_SERVER_ASSEMBLY" --nologo --logger 'console;verbosity=normal' -- xUnit.MaxParallelThreads=2x
  # The browser suites already bundle multiple fixtures concurrently.
  start ui-browser-integration env RAYON_NUM_THREADS=1 DOTNET_TC_CallCounting=0 npm --prefix source/ui run test:browser -- --integration
else
  printf 'SKIP backend, Chromium and integration tests: build or staging failed\n' >&2
  status=1
fi

for pid in "${jobs[@]}"; do
  wait "$pid" || status=1
done
read -r finished _ < /proc/uptime
elapsed=$((10#${finished/./} - 10#${started/./}))
printf 'Total: %d.%02ds\n' "$((elapsed / 100))" "$((elapsed % 100))"
if (( elapsed >= budget_seconds * 100 )); then
  {
    printf 'FAIL: urd test must finish in under %d seconds, including builds. Slowest stages (may overlap):\n' "$budget_seconds"
    sort -nr "$logs/stages" | awk -v logs="$logs" 'NR <= 3 { printf "  %3ds  %s/%s.log\n", $1, logs, $2 }'
    printf 'Clean up slow tests: replace real waits with controlled clocks, optimize or refactor expensive fixtures, and remove redundant or low-value cases without losing coverage.\n'
  } >&2
  status=1
fi
exit "$status"

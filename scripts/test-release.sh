#!/usr/bin/env bash
# Linux source/release fixture checks. Run from any directory in a disposable checkout.
# Resolves the pinned build tools; requires Git and network access or warm caches.
# This does not build release packages or run Chromium and packaged-browser acceptance.
set -euo pipefail

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
cd "$root"

source scripts/unix-build-tools.sh
use_build_tools source

export DOTNET_CLI_TELEMETRY_OPTOUT=1 MSBUILDDISABLENODEREUSE=1
# Do not allow a caller's live-web opt-in or server override to change this scope.
unset URD_TEST_LIVE_WEB URD_TEST_SERVER_ASSEMBLY DOTNET_HOST_PATH

printf '\n== UI checks and unit tests ==\n'
(
  cd source/ui
  npm ci --ignore-scripts --no-audit --no-fund
  npm run check
  npm test
  # The server build stages these assets for the loopback SDK integration tests.
  npm run build
)

printf '\n== VS Code extension unit tests ==\n'
(cd source/vscode && npm test)

printf '\n== Release backend tests (excluding Chromium and live-web fixtures) ==\n'
(
  cd source
  dotnet restore Urd.slnx --locked-mode --disable-parallel -m:1 -nodeReuse:false
  dotnet test Urd.slnx --no-restore --configuration Release --disable-build-servers -m:1 \
    -p:UseSharedCompilation=false --filter 'Category!=BrowserToolLoopback&Category!=LiveWeb'
)

printf '\n== UI/server SDK integration (loopback provider) ==\n'
(cd source/ui && npm run test:integration)

printf '\n== Release selection and source capture fixtures ==\n'
node --test scripts/package.test.mjs scripts/package-target.test.mjs scripts/capture-source.test.mjs scripts/*-release.test.mjs

printf '\n== Archive and editable repository fixtures ==\n'
(
  cd source
  for project in tools/portable-archive/PortableArchive.csproj tools/release-repository/ReleaseRepository.csproj; do
    dotnet restore "$project" --locked-mode --disable-parallel -m:1 -nodeReuse:false
    dotnet build "$project" --no-restore --configuration Release --disable-build-servers -m:1 -p:UseSharedCompilation=false
  done
)
node --test source/tools/portable-archive/portable-archive.test.mjs
sh scripts/release-repository.test.sh "$root/source/tools/release-repository/bin/Release/net10.0/ReleaseRepository.dll"

printf '\nRelease source/fixture checks passed. Chromium and packaged acceptance are separate.\n'

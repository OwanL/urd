#!/usr/bin/env bash
# Shared by the local and release test runners, with the pinned tools already on PATH.
set -euo pipefail
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
cd "$root"

node --test scripts/package.test.mjs scripts/package-target.test.mjs scripts/package-vscode.test.mjs scripts/capture-source.test.mjs scripts/*-release.test.mjs

(
  cd source
  for project in tools/portable-archive/PortableArchive.csproj tools/release-repository/ReleaseRepository.csproj; do
    dotnet build "$project" --configuration Release --disable-build-servers -m:1 \
      -p:RestoreLockedMode=true -p:RestoreDisableParallel=true -p:UseSharedCompilation=false "$@"
  done
)
node --test source/tools/portable-archive/portable-archive.test.mjs
sh scripts/release-repository.test.sh "$root/source/tools/release-repository/bin/Release/net10.0/ReleaseRepository.dll"

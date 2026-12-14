#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 1 || ( $1 != build && $1 != package ) ]]; then
  echo 'Usage: portable-unix.sh build|package' >&2
  exit 2
fi
action=$1
case "$(uname -s):$(uname -m)" in
  Linux:x86_64) rid=linux-x64; driver=linux-x64; lib=so ;;
  Darwin:arm64) rid=osx-arm64; driver=darwin-arm64; lib=dylib ;;
  *) echo 'The native portable trial targets Linux x64 and Apple Silicon macOS.' >&2; exit 1 ;;
esac
root=$(cd "$(dirname "$0")/.." && pwd -P)
source "$root/scripts/unix-build-tools.sh"
use_build_tools "$root/source"

# Prepare on the destination volume. Never publish over another build or its data.
builds_root="$root/builds"
if [[ $action == build && ${URD_BUILD_OUTPUT_ROOT+x} ]]; then
  [[ $URD_BUILD_OUTPUT_ROOT == /* ]] || { echo 'URD_BUILD_OUTPUT_ROOT must be an absolute path.' >&2; exit 1; }
  builds_root=$URD_BUILD_OUTPUT_ROOT
fi
mkdir -p "$builds_root"
work=$(mktemp -d "$builds_root/.build-XXXXXXXX")
trap 'rm -rf "$work"' EXIT
name="Urd-$rid-$(date -u +%Y%m%d-%H%M%S)-${work##*.build-}"
copy="$work/$name"
node "$root/scripts/capture-source.mjs" "$copy"
chmod +x "$copy/Start.sh" "$copy/Host.sh" "$copy/Build.sh" "$copy/Package.sh"
cp -R "$copy/source" "$work/source"
cd "$work/source/ui"
npm ci --ignore-scripts --no-audit --no-fund
npm run build
cd ..
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_CLI_TELEMETRY_OPTOUT=1
# Only editable inputs are present here; seed the repository before publishing app/.
dotnet run --project tools/release-repository/ReleaseRepository.csproj -c Release --no-launch-profile --disable-build-servers -- "$copy"
project=hosting/server/Urd.Server.csproj
properties=("-p:RuntimeIdentifier=$rid" "-p:UrdPackageRuntime=$rid" -p:SelfContained=true)
dotnet restore "$project" "${properties[@]}" --locked-mode --disable-parallel -m:1 -nodeReuse:false
dotnet publish "$project" "${properties[@]}" -c Release -o "$copy/app" --no-restore --disable-build-servers -m:1 -p:UseSharedCompilation=false
for file in "libhostfxr.$lib" "libe_sqlite3.$lib" "libSkiaSharp.$lib" wwwroot/index.html .playwright/package/cli.js; do
  [[ -f "$copy/app/$file" ]] || { echo "Missing published file: $file" >&2; exit 1; }
done
for file in Urd.Server "fd/$rid/fd" ".playwright/node/$driver/node"; do
  [[ -x "$copy/app/$file" ]] || { echo "Missing published executable: $file" >&2; exit 1; }
done
node - "$copy" "$work/source/backend/harness/storage/DatabaseSchema.cs" "$root" "$name" "$rid" <<'NODE'
const fs = require('node:fs');
const { spawnSync } = require('node:child_process');
const [copy, schemaPath, root, buildId, rid] = process.argv.slice(2);
const schema = fs.readFileSync(schemaPath, 'utf8').match(/\bpublic\s+const\s+int\s+CurrentVersion\s*=\s*(\d+)\s*;/);
if (!schema) throw new Error('Cannot find DatabaseSchema.CurrentVersion');
const manifest = { version: 1, buildId, rid, builtAtUtc: new Date().toISOString(), schemaVersion: Number(schema[1]),
  gitCommit: null, gitBranch: null, gitDirty: null };
const git = (...args) => spawnSync('git', ['-C', root, ...args], { encoding: 'utf8' });
if (fs.existsSync(`${root}/.git`)) {
  const commit = git('rev-parse', 'HEAD');
  const branch = git('symbolic-ref', '--quiet', '--short', 'HEAD');
  const status = git('status', '--porcelain');
  if (commit.status === 0) manifest.gitCommit = commit.stdout.trim();
  if (branch.status === 0) manifest.gitBranch = branch.stdout.trim();
  if (status.status === 0) manifest.gitDirty = status.stdout.length > 0;
}
fs.writeFileSync(`${copy}/build-manifest.json`, `${JSON.stringify(manifest, null, 2)}\n`);
NODE
cd "$builds_root"
if [[ $action == build ]]; then
  [[ ! -e "$name" ]]
  mv "$copy" "$name"
  printf 'Staged private copy: %s/%s\n' "$PWD" "$name"
else
  [[ ! -e "$name.tar.gz" ]]
  if [[ $rid == linux-x64 ]]; then
    touch "$copy/app/portable"
  fi
  tar -czf "$work/$name.tar.gz" -C "$work" "$name"
  mv "$work/$name.tar.gz" .
  printf 'Package: %s/%s.tar.gz\n' "$PWD" "$name"
fi

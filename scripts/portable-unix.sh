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
mkdir -p "$root/builds"
work=$(mktemp -d "$root/builds/.build-XXXXXXXX")
trap 'rm -rf "$work"' EXIT
name="Urd-$rid-$(date -u +%Y%m%d-%H%M%S)-${work##*.build-}"
copy="$work/$name"
node "$root/scripts/capture-source.mjs" "$copy"
chmod +x "$copy/Start.sh" "$copy/Build.sh" "$copy/Package.sh"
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
cd "$root/builds"
if [[ $action == build ]]; then
  [[ ! -e "$name" ]]
  mv "$copy" "$name"
  printf 'Staged private copy: %s/%s\n' "$PWD" "$name"
else
  [[ ! -e "$name.tar.gz" ]]
  tar -czf "$work/$name.tar.gz" -C "$work" "$name"
  mv "$work/$name.tar.gz" .
  printf 'Package: %s/%s.tar.gz\n' "$PWD" "$name"
fi

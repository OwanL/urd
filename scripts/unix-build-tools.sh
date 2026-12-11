# Source this file, then call use_build_tools with the captured source directory.
# Pass --installed-only to use PATH and the existing cache without downloading tools.

_urd_error() { printf 'Build tools: %s\n' "$*" >&2; }

_urd_download() {
  curl --fail --silent --show-error --location --proto '=https' --proto-redir '=https' "$1" -o "$2"
}

_urd_hash() {
  if command -v shasum >/dev/null 2>&1; then
    shasum -a "$1" "$2" | awk '{print $1}'
  else
    "sha${1}sum" "$2" | awk '{print $1}'
  fi
}

_urd_verify() {
  local actual
  actual=$(_urd_hash "$1" "$2") || return 1
  if [ "$actual" != "$3" ]; then
    _urd_error "Checksum mismatch: $2"
    return 1
  fi
}

# Only one process populates a given cache entry. Never replace an existing entry.
_urd_install() (
  local destination=$1 kind=$2 mode=$3 lock stage
  if [ "$mode" = --installed-only ]; then
    _urd_error "Required tool not installed: $(basename "$destination"). Install it before running local checks."
    return 1
  fi
  lock="$destination.lock"
  if ! mkdir "$lock" 2>/dev/null; then
    _urd_error "Tool installation is already in progress or has a stale lock: $lock"
    return 1
  fi
  stage=''
  trap 'if [ -n "$stage" ]; then rm -rf -- "$stage"; fi; rmdir "$lock"' EXIT
  if [ -e "$destination" ] || [ -L "$destination" ]; then
    _urd_error "Invalid cached tool: $destination. Remove it and retry."
    return 1
  fi
  stage=$(mktemp -d "$cache/.install-XXXXXXXX") || return 1
  "_urd_install_$kind" "$stage" || return 1
  mv "$stage" "$destination" || return 1
  stage=''
)

_urd_install_node() {
  local stage=$1 name="node-v$node_version-$platform.tar.gz" base sum
  base="https://nodejs.org/dist/v$node_version"
  _urd_download "$base/SHASUMS256.txt" "$stage/sums" || return 1
  sum=$(awk -v name="$name" '$2 == name || $2 == "*" name { print $1 }' "$stage/sums")
  case "$sum" in *[!0123456789abcdef]*|'') _urd_error "Missing Node checksum: $name"; return 1;; esac
  [ "${#sum}" -eq 64 ] || { _urd_error "Invalid Node checksum: $name"; return 1; }
  _urd_download "$base/$name" "$stage/archive" || return 1
  _urd_verify 256 "$stage/archive" "$sum" || return 1
  tar -xzf "$stage/archive" -C "$stage" --strip-components 1 || return 1
  rm "$stage/archive" "$stage/sums" || return 1
  [ "$("$stage/bin/node" --version 2>/dev/null)" = "v$node_version" ] &&
    [ "$("$stage/bin/node" -p 'process.arch' 2>/dev/null)" = "$node_arch" ] || {
    _urd_error 'Invalid Node archive.'; return 1;
  }
}

_urd_install_dotnet() {
  local stage=$1 channel metadata url hash
  channel=${sdk_version%.*}
  metadata="$stage/releases.json"
  _urd_download "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$channel/releases.json" "$metadata" || return 1
  read -r url hash < <("$node" -e '
    const [metadata, version, rid] = process.argv.slice(1);
    const sdk = require(metadata).releases.flatMap(r => r.sdks ?? []).find(s => s.version === version);
    const file = sdk?.files.find(f => f.rid === rid && f.name.endsWith(".tar.gz"));
    if (!file || new URL(file.url).origin !== "https://builds.dotnet.microsoft.com" || !/^[a-f0-9]{128}$/i.test(file.hash)) process.exit(1);
    console.log(file.url, file.hash.toLowerCase());
  ' "$metadata" "$sdk_version" "$rid") || { _urd_error "No verified .NET SDK $sdk_version for $rid."; return 1; }
  _urd_download "$url" "$stage/archive" || return 1
  _urd_verify 512 "$stage/archive" "$hash" || return 1
  tar -xzf "$stage/archive" -C "$stage" || return 1
  rm "$stage/archive" "$metadata" || return 1
  _urd_dotnet_ok "$stage/dotnet" || { _urd_error 'Invalid .NET SDK archive.'; return 1; }
}

_urd_install_npm() {
  local stage=$1 hash
  _urd_download "https://registry.npmjs.org/npm/$npm_version" "$stage/metadata.json" || return 1
  hash=$("$node" -e 'const m=require(process.argv[1]); const i=m.dist && m.dist.integrity; if(!/^sha512-[A-Za-z0-9+/]{86}==$/.test(i||"")) process.exit(1); console.log(Buffer.from(i.slice(7),"base64").toString("hex"))' "$stage/metadata.json") || { _urd_error 'Invalid npm integrity.'; return 1; }
  _urd_download "https://registry.npmjs.org/npm/-/npm-$npm_version.tgz" "$stage/archive" || return 1
  _urd_verify 512 "$stage/archive" "$hash" || return 1
  tar -xzf "$stage/archive" -C "$stage" --strip-components 1 || return 1
  rm "$stage/archive" "$stage/metadata.json" || return 1
  [ "$("$node" "$stage/bin/npm-cli.js" --version 2>/dev/null)" = "$npm_version" ] || { _urd_error 'Invalid npm archive.'; return 1; }
  ln -s npm-cli.js "$stage/bin/npm" || return 1
}

_urd_dotnet_ok() {
  local sdks info
  [ -x "$1" ] || return 1
  sdks=$("$1" --list-sdks 2>/dev/null) || return 1
  printf '%s\n' "$sdks" | awk -v version="$sdk_version" '$1 == version && $2 ~ /^\[/ { found = 1 } END { exit !found }' || return 1
  info=$("$1" --info 2>/dev/null) || return 1
  printf '%s\n' "$info" | grep -E "^[[:space:]]*Architecture:[[:space:]]*$dotnet_arch[[:space:]]*$" >/dev/null
}

use_build_tools() {
  local source=${1-} mode=${2-} sdk_version node_version npm_version platform rid node_arch dotnet_arch cache node node_dir dotnet dotnet_dir npm_dir candidate
  [ -f "$source/global.json" ] && [ -f "$source/ui/package.json" ] || { _urd_error 'Expected captured source with global.json and ui/package.json.'; return 1; }
  case "$(uname -s):$(uname -m)" in
    Linux:x86_64) platform=linux-x64; rid=linux-x64; node_arch=x64; dotnet_arch=x64 ;;
    Darwin:arm64) platform=darwin-arm64; rid=osx-arm64; node_arch=arm64; dotnet_arch=arm64 ;;
    *) _urd_error 'Only native Linux x64 and macOS arm64 are supported.'; return 1 ;;
  esac
  # Reject ambiguous or non-exact pins rather than interpreting version ranges.
  sdk_version=$(sed -n 's/^[[:space:]]*"version"[[:space:]]*:[[:space:]]*"\([0-9.]*\)"[[:space:]]*,\{0,1\}[[:space:]]*$/\1/p' "$source/global.json")
  node_version=$(sed -n 's/^[[:space:]]*"node"[[:space:]]*:[[:space:]]*"\([0-9.]*\)"[[:space:]]*,\{0,1\}[[:space:]]*$/\1/p' "$source/ui/package.json")
  npm_version=$(sed -n 's/^[[:space:]]*"npm"[[:space:]]*:[[:space:]]*"\([0-9.]*\)"[[:space:]]*,\{0,1\}[[:space:]]*$/\1/p' "$source/ui/package.json")
  for candidate in "$sdk_version" "$node_version" "$npm_version"; do
    printf '%s\n' "$candidate" | grep -Ex '[0-9]+\.[0-9]+\.[0-9]+' >/dev/null && [ "$(printf '%s\n' "$candidate" | wc -l | tr -d ' ')" = 1 ] || { _urd_error 'Tool versions must be unambiguous exact x.y.z pins.'; return 1; }
  done
  [ -n "${HOME-}" ] || { _urd_error 'HOME is required for the build tools cache.'; return 1; }
  if [ "$platform" = darwin-arm64 ]; then cache="$HOME/Library/Caches/Urd/tools"; else cache="${XDG_CACHE_HOME:-$HOME/.cache}/Urd/tools"; fi
  mkdir -p "$cache" || return 1

  node=$(command -v node 2>/dev/null || :)
  if [ -z "$node" ] || [ "$("$node" --version 2>/dev/null)" != "v$node_version" ] || [ "$("$node" -p 'process.arch' 2>/dev/null)" != "$node_arch" ]; then
    node="$cache/node-$node_version-$platform/bin/node"
    if [ ! -e "$node" ]; then _urd_install "$cache/node-$node_version-$platform" node "$mode" || return 1; fi
    [ "$("$node" --version 2>/dev/null)" = "v$node_version" ] && [ "$("$node" -p 'process.arch' 2>/dev/null)" = "$node_arch" ] || { _urd_error "Invalid cached Node: $node"; return 1; }
  fi
  node_dir=$(cd "$(dirname "$node")" && pwd -P) || return 1
  node="$node_dir/$(basename "$node")"
  dotnet=$(command -v dotnet 2>/dev/null || :)
  if [ -z "$dotnet" ] || ! _urd_dotnet_ok "$dotnet"; then
    dotnet_dir="$cache/dotnet-$sdk_version-$rid"
    dotnet="$dotnet_dir/dotnet"
    if [ ! -e "$dotnet" ]; then _urd_install "$dotnet_dir" dotnet "$mode" || return 1; fi
    _urd_dotnet_ok "$dotnet" || { _urd_error "Invalid cached SDK: $dotnet_dir"; return 1; }
  else
    dotnet_dir=$(cd "$(dirname "$dotnet")" && pwd -P) || return 1
  fi
  # Reuse npm only when it is the one selected alongside this Node.
  npm_dir=$node_dir
  if [ ! -x "$npm_dir/npm" ] || [ "$(PATH="$node_dir:$PATH" "$npm_dir/npm" --version 2>/dev/null)" != "$npm_version" ]; then
    npm_dir="$cache/npm-$npm_version/bin"
    if [ ! -e "$npm_dir/npm" ]; then _urd_install "$cache/npm-$npm_version" npm "$mode" || return 1; fi
    [ -x "$npm_dir/npm" ] && [ "$(readlink "$npm_dir/npm" 2>/dev/null)" = npm-cli.js ] && [ "$("$node" "$npm_dir/npm-cli.js" --version 2>/dev/null)" = "$npm_version" ] || { _urd_error "Invalid cached npm: $npm_dir"; return 1; }
  fi
  PATH="$npm_dir:$node_dir:$dotnet_dir:$PATH"
  export PATH
  if [ "$dotnet" = "$cache/dotnet-$sdk_version-$rid/dotnet" ]; then
    DOTNET_ROOT=$dotnet_dir
    export DOTNET_ROOT
  fi
}

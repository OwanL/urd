#!/usr/bin/env bash
# Run in the captured source/ tree, on Linux x64 only. The toolchain stays in the build cache.
set -euo pipefail
source "$(dirname "$0")/unix-build-tools.sh"

_urd_install_zig() {
  local stage=$1
  _urd_download "https://ziglang.org/download/$zig_version/zig-x86_64-linux-$zig_version.tar.xz" "$stage/archive" || return 1
  _urd_verify 256 "$stage/archive" 02aa270f183da276e5b5920b1dac44a63f1a49e55050ebde3aecc9eb82f93239 || return 1
  tar -xJf "$stage/archive" -C "$stage" --strip-components 1 || return 1
  rm "$stage/archive"
}

zig_version=0.15.2
cache="${XDG_CACHE_HOME:-$HOME/.cache}/Urd/tools"
zig="$cache/zig-$zig_version-linux-x64"
mkdir -p "$cache"
if [[ ! -e $zig ]]; then _urd_install "$zig" zig ''; fi
[[ $("$zig/zig" version) == "$zig_version" ]] || { _urd_error "Invalid cached Zig: $zig"; exit 1; }
export PATH="$zig:$PATH"

project=hosting/shell-supervisor/Urd.ShellSupervisor.csproj
out=hosting/shell-supervisor/bin/publish
dotnet restore "$project" --locked-mode --disable-parallel -m:1 -nodeReuse:false
dotnet publish "$project" -c Release -o "$out" --no-restore --disable-build-servers -m:1 -p:UseSharedCompilation=false
install -m 755 "$out/Urd.ShellSupervisor" "$1/Urd.ShellSupervisor"

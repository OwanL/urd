#!/usr/bin/env bash
# Run from the checkout root against a built Linux x64 server directory.
set -euo pipefail
[[ $(uname -sm) == 'Linux x86_64' && $# == 1 && -f $1/Urd.Server && -x $1/Urd.Server && ! -L $1/Urd.Server ]] || exit 2
runtime=${DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v dotnet)")")}
work=$(mktemp -d /tmp/urd-cli.XXXXXXXX)
readonly work
owned() {
  [[ $work =~ ^/tmp/urd-cli\.[[:alnum:]]{8}$ && -d $work && -O $work && ! -L $work ]]
}
owned || exit 2
readonly master="${work:?}/portable copy" home="$work/home"
readonly stage="$master/builds/Urd-B" host_build="$master/builds/Urd-A"
server_pids() {
  local exe pid
  for exe in /proc/[0-9]*/exe; do
    if [[ $exe -ef $1/app/Urd.Server ]]; then
      pid=${exe%/exe}
      echo "${pid##*/}"
    fi
  done
}
cleanup() {
  owned || return 1
  # Also catch a detached `urd start` if a later assertion failed.
  local copy pid
  for copy in "$master" "$host_build" "$stage"; do
    for pid in $(server_pids "$copy"); do
      if [[ /proc/$pid/exe -ef $copy/app/Urd.Server ]]; then
        kill "$pid" 2>/dev/null || :
      fi
    done
  done
  rm -rf -- "${work:?}"
}
trap cleanup EXIT
trap 'echo "Lifecycle check failed at line $LINENO" >&2' ERR
set -E
mkdir -p "$master/app/runtimes" "$master/source" "$home" "$work/caller" "$work/bin"
cp -R -- "$1"/{Urd.Server,*.dll,*.json,agent-bin,skills} "$master/app/"
cp -R -- "$1/runtimes/linux-x64" "$master/app/runtimes/"
cp Start.sh "$master/"
touch "$master/source/Urd.slnx" "$master/app/portable" "$home/.bashrc"
cd "$work/caller"
# No inherited profile, command, desktop, or session keyring. Only expose the launcher tools.
for tool in bash dirname uname mktemp; do ln -s "$(type -P "$tool")" "$work/bin/"; done
sandbox=(env -i HOME="$home" SHELL=/bin/bash TMPDIR="$work" DOTNET_ROOT="$runtime"
  DBUS_SESSION_BUS_ADDRESS="unix:path=$work/no-bus" XDG_RUNTIME_DIR="$work" PATH="$work/bin")
cli() {
  timeout 30 "${sandbox[@]}" /bin/bash -ec 'source ~/.bashrc; [[ $(type -P urd) == "$HOME/.local/bin/urd" ]]; exec urd "$@"' bash "$@"
}
await_ready() {
  for ((i=0; i<300; i++)); do
    if [[ $(grep -c "$1" "$work/origin") -ge ${2:-1} ]]; then return; fi
    kill -0 "$server" || return 1
    sleep .1
  done
  return 1
}
await_exit() {
  timeout 30 tail --pid="$server" -s .1 -f /dev/null
  wait "$server"
}
bound_to() {
  [[ $1 == "$master" || $1 == "$host_build" || $1 == "$stage" ]] || return 1
  [[ -f $1/app/Urd.Server && ! -L $1/app/Urd.Server ]] || return 1
  # The two builds have identical bytes. Prove which executable the command needs.
  cli --help >/dev/null
  chmod a-x "$1/app/Urd.Server"
  if cli --help >/dev/null 2>&1; then
    echo "urd did not use $1" >&2
    return 1
  fi
  chmod u+x "$1/app/Urd.Server"
}

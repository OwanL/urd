#!/usr/bin/env bash
set -eu
usage() {
  echo 'Usage: Start.sh [--no-open] [--data-root <absolute directory> | --isolated-profile]' >&2
  exit 2
}

open_browser=yes
data_root=
seen_no_open=no
seen_data_root=no
seen_isolated_profile=no
while (($#)); do
  case "$1" in
    --no-open)
      [[ $seen_no_open == no ]] || usage
      seen_no_open=yes
      open_browser=no
      shift
      ;;
    --data-root)
      [[ $seen_data_root == no && $# -ge 2 ]] || usage
      seen_data_root=yes
      data_root=$2
      [[ $data_root == /* ]] || usage
      shift 2
      ;;
    --isolated-profile)
      [[ $seen_isolated_profile == no ]] || usage
      seen_isolated_profile=yes
      shift
      ;;
    *)
      usage
      ;;
  esac
done

if [[ $seen_isolated_profile == yes ]]; then
  [[ $seen_data_root == no ]] || usage
  temporary_directory=${TMPDIR:-/tmp}
  if [[ $temporary_directory != /* ]]; then
    echo 'TMPDIR must be an absolute path for an isolated profile.' >&2
    exit 1
  fi
  data_root=$(mktemp -d "$temporary_directory/urd-isolated-XXXXXXXXXX")
elif [[ $seen_data_root == no ]]; then
  case "$(uname -s)" in
    Darwin)
      data_root="$HOME/Library/Application Support/Urd/profile"
      ;;
    Linux)
      data_home=${XDG_DATA_HOME:-}
      [[ $data_home == /* ]] || data_home="$HOME/.local/share"
      data_root="$data_home/urd/profile"
      ;;
    *)
      echo 'Unsupported operating system for the default profile location.' >&2
      exit 1
      ;;
  esac
fi

root=$(cd "$(dirname "$0")" && pwd -P)
if [[ ! -x "$root/app/Urd.Server" ]]; then
  echo 'Missing executable app/Urd.Server. Start an extracted Unix package or build a copy first.' >&2
  exit 1
fi
# Keep the server in the foreground: it owns the lock and receives terminal signals directly.
# Only open a browser after Kestrel reports its actual loopback address.
ready() {
  local record pattern='^\{"event":"urd-ready","origin":"(http://127\.0\.0\.1:[0-9]+)"\}$'
  IFS= read -r record || return 0
  if [[ ! $record =~ $pattern ]]; then
    printf 'Unexpected readiness record: %s\n' "$record" >&2
    return 1
  fi
  local origin=${BASH_REMATCH[1]}
  printf '%s\n' "$origin"
  [[ $open_browser == yes ]] || return 0
  local opener=xdg-open
  [[ $(uname -s) != Darwin ]] || opener=open
  if ! "$opener" "$origin" </dev/null >/dev/null 2>&1; then
    printf 'Open %s in a browser.\n' "$origin" >&2
  fi
}
cd "$root"
restart=${URD_PORTABLE_START:-}
unset URD_PORTABLE_START
if [[ ( $seen_data_root == no || $restart == restart ) && $seen_isolated_profile == no && ${URD_SKIP_CLI_SETUP:-} != 1 &&
      -z ${!URD_HOST_@} && ! ${URD_BUILD_OUTPUT_ROOT+x} ]]; then
  export URD_PORTABLE_START=$$
fi
exec ./app/Urd.Server --data-root "$data_root" --port 0 --no-tray --portable > >(ready)

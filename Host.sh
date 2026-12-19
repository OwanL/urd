#!/usr/bin/env bash
set -euo pipefail

usage() {
  echo 'Usage: Host.sh [--standalone] [--data-root <absolute directory>] [--port <port>] [--builds-root <absolute directory>] [--source-root <absolute directory>] [--state-file <absolute path>] [--no-tray] [--startup-timeout-seconds <seconds>] [--trial-timeout-seconds <seconds>] [--git-bash <absolute path>]' >&2
  exit 2
}

root=$(cd "$(dirname "$0")" && pwd -P)
case "$(uname -s)" in
  Darwin) data_root="$HOME/Library/Application Support/Urd/profile"; driver=darwin-arm64 ;;
  Linux)
    data_home=${XDG_DATA_HOME:-}
    [[ $data_home == /* ]] || data_home="$HOME/.local/share"
    data_root="$data_home/urd/profile"
    driver=linux-x64
    ;;
  *) echo 'Unsupported operating system.' >&2; exit 1 ;;
esac
builds_root="$root/builds"
source_root=$root
state_file=
port=8765
args=()
seen=' '
while (($#)); do
  option=$1
  case "$option" in
    --no-tray|--standalone)
      [[ $seen != *" $option "* ]] || usage
      seen+="$option "
      args+=("$option")
      shift ;;
    --data-root|--port|--builds-root|--source-root|--state-file|--startup-timeout-seconds|--trial-timeout-seconds|--git-bash)
      [[ $seen != *" $option "* && $# -ge 2 && -n $2 ]] || usage
      seen+="$option "
      value=$2
      case "$option" in
        --data-root|--builds-root|--source-root|--state-file|--git-bash) [[ $value == /* ]] || usage ;;
        *) [[ $value =~ ^[0-9]+$ ]] || usage ;;
      esac
      case "$option" in
        --data-root) data_root=$value ;;
        --builds-root) builds_root=$value ;;
        --source-root) source_root=$value ;;
        --state-file) state_file=$value ;;
        --port) port=$value ;;
        *) args+=("$option" "$value") ;;
      esac
      shift 2 ;;
    *) usage ;;
  esac
done
[[ $data_root == /* && $port =~ ^[0-9]+$ ]] || usage
state_file=${state_file:-$data_root/host-state.json}

# Portable builds include Node for Playwright; no system Node installation is required.
node=
shopt -s nullglob
for candidate in "$builds_root"/*; do
  runtime="$candidate/app/.playwright/node/$driver/node"
  if [[ -d $candidate && ! -L $candidate && -d $candidate/app && ! -L $candidate/app
        && -f $candidate/app/Urd.Server && -x $candidate/app/Urd.Server && ! -L $candidate/app/Urd.Server
        && -d $candidate/app/wwwroot && ! -L $candidate/app/wwwroot
        && -f $candidate/app/wwwroot/index.html && ! -L $candidate/app/wwwroot/index.html
        && ! -L $candidate/app/.playwright && ! -L $candidate/app/.playwright/node
        && ! -L $candidate/app/.playwright/node/$driver && ! -L $runtime && -f $runtime && -x $runtime ]]; then
    node=$runtime
    break
  fi
done
if [[ -z $node ]]; then
  node=$(command -v node || true)
fi
if [[ -z $node ]]; then
  echo 'No bundled or system Node runtime found to select a host build.' >&2
  exit 1
fi
boot_build=$("$node" "$root/scripts/host-bootstrap.cjs" "$builds_root" "$state_file" "$data_root" "$HOME")
args+=(--data-root "$data_root" --port "$port" --builds-root "$builds_root" --source-root "$source_root" --state-file "$state_file")
unset URD_PORTABLE_START
if [[ $seen == *' --standalone '* && $seen != *' --data-root '* && ${URD_SKIP_CLI_SETUP:-} != 1 &&
      -z ${!URD_HOST_@} && ! ${URD_BUILD_OUTPUT_ROOT+x} ]]; then
  export URD_PORTABLE_START=host
fi
exec "$boot_build/app/Urd.Server" --host "${args[@]}"

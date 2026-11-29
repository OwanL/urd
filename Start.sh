#!/usr/bin/env bash
set -eu
case "$#:${1-}" in
  0:) open_browser=yes ;;
  1:--no-open) open_browser=no ;;
  *) echo 'Usage: Start.sh [--no-open]' >&2; exit 2 ;;
esac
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
exec ./app/Urd.Server --data-root "$root/data" --port 0 --no-tray > >(ready)

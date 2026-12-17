#!/usr/bin/env bash
set -euo pipefail
source scripts/command-fixture.sh

launch() {
  local copy=$1
  shift
  : >"$work/origin"
  "${sandbox[@]}" URD_SKIP_CLI_SETUP="${skip:-}" /bin/bash -ec 'source ~/.bashrc; exec "$@"' bash \
    "$copy/Start.sh" --no-open "$@" >"$work/origin" &
  server=$!
  await_ready '^http://127\.0\.0\.1:'
}

launch "$master"
bound_to "$master"
[[ $(cli status) == "$(<"$work/origin")" ]]
# Materialize a second runnable build, without invoking build tools or restoring packages.
mkdir -p "$stage"
cp -R "$master"/{Start.sh,app} "$stage/"
bound_to "$master"
cli stop
await_exit
launch "$stage"
bound_to "$stage"
cli logs >/dev/null
cli stop
await_exit
# Keep the first launcher outside the server lease while a second cold start joins.
sed -i '2i echo started >>"$HOME/spawns"; /bin/sleep 1' "$stage/Start.sh"
cli start >"$work/restarted" &
first=$!
cli start >"$work/joined" &
second=$!
wait "$first"
wait "$second"
[[ $(<"$home/spawns") == started ]]
cmp "$work/restarted" "$work/joined"
cp "$master/Start.sh" "$stage/Start.sh"
origin=$(<"$work/restarted")
[[ $origin == http://127.0.0.1:* && $origin == "$(cli status)" ]]
previous=$(server_pids "$stage")
[[ -n $previous && $(cli start) == "$origin" && $(server_pids "$stage") == "$previous" ]]
restarted=$(cli restart)
[[ $restarted == http://127.0.0.1:* && $restarted == "$(cli status)" ]]
[[ -n $(server_pids "$stage") && $(server_pids "$stage") != "$previous" ]]
bound_to "$stage"
cli stop
skip=1 launch "$master"
bound_to "$stage"
kill "$server"
await_exit
launch "$master" --isolated-profile
bound_to "$stage"
kill "$server"
await_exit
# A non-portable owner revokes the earlier automatic start, even after exit.
: >"$work/origin"
"${sandbox[@]}" INVOCATION_ID=owned-test "$master/app/Urd.Server" --data-root "$home/.local/share/urd/profile" \
  --port 0 --no-tray >"$work/origin" &
server=$!
await_ready '"event":"urd-ready"'
cli status >/dev/null
if cli stop 2>/dev/null; then exit 1; fi
kill "$server"
await_exit
if cli start 2>/dev/null; then exit 1; fi

#!/usr/bin/env bash
set -euo pipefail
launcher=$PWD/source/vscode/launcher.js
source scripts/command-fixture.sh

open_sidebar() {
  timeout 30 "${sandbox[@]}" URD_PROFILE_ROOT="${isolated[0]}" "$(type -P node)" - "$launcher" "$1" "${2:-}" <<'NODE'
const { StartLauncher } = require(process.argv[2]);
new StartLauncher().launch(process.argv[3], { managed: process.argv[4] === 'managed' }).then(console.log);
NODE
}

launch() {
  local copy=$1
  shift
  : >"$work/origin"
  : >"$work/stderr"
  "${sandbox[@]}" /bin/bash "$copy/Start.sh" --no-open "$@" >"$work/origin" 2>"$work/stderr" &
  server=$!
  await_ready '^http://127\.0\.0\.1:'
}

check_ui_host() {
  node --input-type=module - "$(<"$work/origin")" <<'NODE'
import assert from 'node:assert/strict';

const [origin] = process.argv.slice(2);
const response = await fetch(`${origin}/health`, { signal: AbortSignal.timeout(5000) });
assert.equal(response.status, 204, `Unexpected /health response: ${response.status}`);
NODE
}

mkdir -p "$stage"
cp -R -- "$master"/{Start.sh,app} "$stage/"
launch "$master"
check_ui_host

# A second copy must not select another port or replace the default-profile server.
status=0
timeout 30 "${sandbox[@]}" /bin/bash "$stage/Start.sh" --no-open >"$work/second-origin" 2>"$work/second-stderr" || status=$?
if [[ $status == 0 || $status == 124 || -n $(server_pids "$stage") ]]; then
  echo 'A second portable copy started against the active profile.' >&2
  exit 1
fi
[[ $(server_pids "$master") == "$server" ]]
check_ui_host
primary=$server
default_origin=$(<"$work/origin")
default_root="$home/.local/share/urd/profile"
[[ $("${sandbox[@]}" "$home/.local/bin/urd" status) == "$default_origin" ]]

# Urd Bash inherits its own profile, even when the default profile is also running.
launch "$stage" --isolated-profile
check_ui_host
isolated=("$work"/urd-isolated-*)
[[ ${#isolated[@]} == 1 && -d ${isolated[0]} ]]
session=42c2ae43-cb1b-400e-95b8-b8b96ec3569f
cli=("${sandbox[@]}" URD_PROFILE_ROOT="${isolated[0]}" URD_SESSION_ID="$session" "$stage/app/agent-bin/urd")
[[ $("${cli[@]}" status) == "$(<"$work/origin")" ]]
[[ $("${cli[@]}" status --data-root "$default_root") == "$default_origin" ]]
# Even when opened from the isolated profile, the sidebar reuses the normal terminal launch.
[[ $(open_sidebar "$stage") == "$default_origin" ]]
[[ $("${cli[@]}" settings set maxSubagentDepth 37) == '{"saved":true}' ]]
[[ $("${cli[@]}" settings) == *'"maxSubagentDepth":37'* ]]
[[ $("${cli[@]}" settings --data-root "$default_root") != *'"maxSubagentDepth":37'* ]]
[[ $("${cli[@]}" sql 'SELECT $session') == *"$session"* ]]
if "${cli[@]}" sql 'SELECT $session' --data-root "$default_root" 2>"$work/sql-error"; then exit 1; fi
grep -Fq '$session requires' "$work/sql-error"
[[ $(<"$home/.local/bin/.urd-target") == "$master/app/Urd.Server" ]]
kill "$server"
await_exit
[[ -z $(server_pids "$stage") ]]
# Never silently fall back to the default after the inherited profile exits.
if "${cli[@]}" status 2>"$work/status-error"; then exit 1; fi
grep -q 'Could not verify' "$work/status-error"
server=$primary
kill "$server"
await_exit
[[ -z $(server_pids "$master") ]]

# The managed launch outlives the editor without retargeting the standalone CLI.
open_sidebar "$stage" managed >"$work/origin"
check_ui_host
server=$(server_pids "$stage")
[[ $server =~ ^[1-9][0-9]*$ ]]
[[ $(open_sidebar "$master" managed) == "$(<"$work/origin")" ]]
[[ $(open_sidebar "$master") == "$(<"$work/origin")" ]]
[[ $(server_pids "$stage") == "$server" && -z $(server_pids "$master") ]]
[[ $(<"$home/.local/bin/.urd-target") == "$master/app/Urd.Server" ]]
kill "$server"
timeout 30 tail --pid="$server" -s .1 -f /dev/null

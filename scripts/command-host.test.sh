#!/usr/bin/env bash
set -euo pipefail
checkout=$PWD
source scripts/command-fixture.sh

mkdir -p "$host_build" "$master/scripts" "$master/app/wwwroot"
touch "$master/app/wwwroot/index.html"
mv "$master/app" "$host_build/"
cp "$checkout/Host.sh" "$master/"
cp "$checkout/scripts/host-bootstrap.cjs" "$master/scripts/"
ln -s "$(type -P node)" "$work/bin/node"

start_host() {
  : >"$work/origin"
  : >"$work/stderr"
  "${sandbox[@]}" "$master/Host.sh" --standalone --no-tray --port 0 >"$work/origin" 2>"$work/stderr" &
  server=$!
  await_ready '"event":"urd-ready"'
}

api_request() {
  local method=$1 route=$2 body=$3 expected=$4
  "${sandbox[@]}" node --input-type=module - "$work/origin" "$method" "$route" "$body" "$expected" <<'NODE'
import fs from 'node:fs';

const [readyPath, method, route, body, expected] = process.argv.slice(2);
const ready = fs.readFileSync(readyPath, 'utf8').trim().split(/\r?\n/).at(-1);
const { origin } = JSON.parse(ready);
const options = method === 'GET' ? {
  headers: { 'X-Urd-Client': 'browser' },
} : {
  method,
  headers: { 'X-Urd-Client': 'browser', 'content-type': 'application/json' },
  body,
};
const response = await fetch(new URL(route, origin), options);
const text = await response.text();
if (response.status !== Number(expected))
  throw Error(`${method} ${route} returned ${response.status}, expected ${expected}: ${text}`);
process.stdout.write(text);
NODE
}

current() {
  local build=$1 trial=${2:-}
  api_request GET /api/builds '' 200 | node -e '
    const status = JSON.parse(require("node:fs").readFileSync(0, "utf8"));
    const [build, trial] = process.argv.slice(1);
    if (!status.supervised || status.currentBuildId !== build ||
        (status.trial?.candidateBuildId ?? "") !== trial)
      throw Error(JSON.stringify(status));
  ' "$build" "$trial"
  [[ $(<"$home/.local/bin/.urd-target") == "$master/builds/$build/app/Urd.Server" ]]
}

start_host
current Urd-A
cp -R "$host_build" "$stage"

# A broken candidate rolls back through the supervisor and republishes A's ready command target.
mv "$stage/app/Urd.Server.dll" "$work/"
api_request POST /api/builds/switch '{"buildId":"Urd-B"}' 202 >/dev/null
await_ready '"event":"urd-ready"' 2
grep -q '"status":"rolled-back"' "$home/.local/share/urd/profile/host-state.json"
current Urd-A
mv "$work/Urd.Server.dll" "$stage/app/"

# Exercise the same build actions exposed by the settings UI, not the retired profile CLI.
api_request POST /api/builds/switch '{"buildId":"Urd-B"}' 202 >/dev/null
await_ready '"event":"urd-ready"' 3
current Urd-B Urd-B
api_request POST /api/builds/rollback '{}' 202 >/dev/null
await_ready '"event":"urd-ready"' 4
current Urd-A
api_request POST /api/builds/switch '{"buildId":"Urd-B"}' 202 >/dev/null
await_ready '"event":"urd-ready"' 5
current Urd-B Urd-B
api_request POST /api/builds/confirm '{}' 200 >/dev/null
current Urd-B

# The confirmed build boots from durable host state without the original supervisor build.
kill "$server"
await_exit
mv "$host_build" "$work/retired"
start_host
current Urd-B
kill "$server"
await_exit

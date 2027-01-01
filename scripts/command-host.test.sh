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
  "${sandbox[@]}" node --input-type=module - "$work/origin" "$@" <<'NODE'
import { once } from 'node:events';
import fs from 'node:fs';
import http from 'node:http';
import { text } from 'node:stream/consumers';

const [readyPath, method, route, body, expected, build, trial] = process.argv.slice(2);
const ready = fs.readFileSync(readyPath, 'utf8').trim().split(/\r?\n/).at(-1);
const { origin } = JSON.parse(ready);
const headers = { 'X-Urd-Client': 'browser' };
if (body) headers['content-type'] = 'application/json';
const request = http.request(new URL(route, origin), { method, headers });
request.end(body);
const [response] = await once(request, 'response');
const result = await text(response);
if (response.statusCode !== Number(expected))
  throw Error(`${method} ${route} returned ${response.statusCode}, expected ${expected}: ${result}`);
if (build) {
  const status = JSON.parse(result);
  if (!status.supervised || status.currentBuildId !== build ||
      (status.trial?.candidateBuildId ?? '') !== trial)
    throw Error(result);
}
NODE
}

current() {
  local build=$1 trial=${2:-}
  api_request GET /api/builds '' 200 "$build" "$trial"
  [[ $(<"$home/.local/bin/.urd-target") == "$master/builds/$build/app/Urd.Server" ]]
}

start_host
current Urd-A
cp -R "$host_build" "$stage"

# A broken candidate rolls back through the supervisor and republishes A's ready command target.
mv "$stage/app/Urd.Server.dll" "$work/"
api_request POST /api/builds/switch '{"buildId":"Urd-B"}' 202
await_ready '"event":"urd-ready"' 2
grep -q '"status":"rolled-back"' "$home/.local/share/urd/profile/host-state.json"
current Urd-A
mv "$work/Urd.Server.dll" "$stage/app/"

# Exercise the same build actions exposed by the settings UI, not the retired profile CLI.
api_request POST /api/builds/switch '{"buildId":"Urd-B"}' 202
await_ready '"event":"urd-ready"' 3
current Urd-B Urd-B
api_request POST /api/builds/rollback '{}' 202
await_ready '"event":"urd-ready"' 4
current Urd-A
api_request POST /api/builds/switch '{"buildId":"Urd-B"}' 202
await_ready '"event":"urd-ready"' 5
current Urd-B Urd-B
api_request POST /api/builds/confirm '{}' 200
current Urd-B

# The confirmed build boots from durable host state without the original supervisor build.
kill "$server"
await_exit
mv "$host_build" "$work/retired"
start_host
current Urd-B
kill "$server"
await_exit

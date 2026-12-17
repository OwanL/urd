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
"${sandbox[@]}" "$master/Host.sh" --standalone --no-tray --port 0 >"$work/origin" &
server=$!
await_ready '"event":"urd-ready"'

# Check both the actual CLI executable and the child answering profile commands.
current() {
  bound_to "$master/builds/$1"
  cli builds | node -e '
    const status = JSON.parse(require("node:fs").readFileSync(0, "utf8"));
    const [build, trial] = process.argv.slice(1);
    if (!status.Supervised || status.CurrentBuildId !== build || status.Trial !== (trial ?? null))
      throw Error(JSON.stringify(status));' "$@"
}
current Urd-A
cp -R "$host_build" "$stage"
# Valid catalog entry, broken runtime: switching must fail and restore A.
mv "$stage/app/Urd.Server.dll" "$work/"
if cli switch Urd-B; then exit 1; fi
await_ready '"event":"urd-ready"' 2
grep -q '"status":"rolled-back"' "$home/.local/share/urd/profile/host-state.json"
current Urd-A
mv "$work/Urd.Server.dll" "$stage/app/"
cli switch Urd-B
current Urd-B Urd-B
cli rollback
current Urd-A
cli switch Urd-B
current Urd-B Urd-B
cli keep
current Urd-B
cli restart
current Urd-B
cli stop
await_exit
# A was the prior supervisor. Kept B must now boot without it.
mv "$host_build" "$work/retired"
cli start
current Urd-B
cli stop

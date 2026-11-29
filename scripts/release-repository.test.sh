#!/bin/sh
# Run with Node, Git and the built ReleaseRepository tool. Uses only disposable local copies.
set -eu
[ "$#" = 1 ] || { echo 'Usage: sh scripts/release-repository.test.sh <ReleaseRepository.dll or executable>' >&2; exit 1; }
tool=$(cd "$(dirname "$1")" && pwd -P)/$(basename "$1")
scripts=$(cd "$(dirname "$0")" && pwd -P)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
export GIT_AUTHOR_NAME=Trial GIT_AUTHOR_EMAIL=trial@example.invalid
export GIT_COMMITTER_NAME=$GIT_AUTHOR_NAME GIT_COMMITTER_EMAIL=$GIT_AUTHOR_EMAIL
cd "$work"; mkdir -p builder/source builder/docs builder/scripts; cd builder
cp "$scripts/capture-source.mjs" "$scripts/release-git-exclude" scripts/
cp "$scripts/../.gitattributes" "$scripts/../.gitignore" .
for file in README.md LICENSE AGENTS.md .editorconfig Build.sh Start.sh Package.sh \
  source/edited source/deleted docs/guide; do printf 'original\n' > "$file"; done
for file in Build.cmd 'Run Staged Build.cmd' Package.cmd; do printf 'echo original\r\n' > "$file"; done
chmod +x Build.sh Start.sh Package.sh
git init -q --initial-branch=main
echo private > private-history; git add .; git commit -qm 'private builder history'
private=$(git rev-parse HEAD:private-history); git rm -q private-history; git commit -qm release
git remote add secret ../private-repo
mkdir data; printf 'private\n' > data/profile; printf 'private\n' > source/credentials.json
release=$(git rev-parse HEAD)
old="$work/old copy"; new="$work/new copy"
seed() {
  case "$tool" in *.dll) dotnet "$tool" "$1" ;; *) "$tool" "$1" ;; esac
}
capture() { node scripts/capture-source.mjs "$1"; seed "$1"; }
capture "$old"
printf 'release two\n' > docs/guide; capture "$new"
cd "$old"
[ -z "$(git status --porcelain)" ]; [ "$(git branch --show-current)" = custom ]
[ "$(git rev-parse HEAD)" = "$(git rev-parse urd-base)" ]
[ "$(git rev-list --all --count)" = 1 ]; [ -z "$(git remote)" ]
[ "$(cat scripts/.urd-base)" = "$release" ]
fsck=$(git fsck --strict --unreachable); [ -z "$fsck" ]
if seed "$old" 2>/dev/null; then exit 1; fi
if git cat-file -e "$private" 2>/dev/null; then exit 1; fi
[ ! -e .git/logs ]; [ ! -e .git/hooks ]; [ ! -e source/credentials.json ]; [ ! -e data ]
mkdir app data builds; touch app/runtime data/canary builds/previous unins000.exe .urd-install Start.exe
printf 'my edit\n' > source/edited; rm source/deleted; echo 'my addition' > 'source/new file'
printf '%s\n' ' D source/deleted' ' M source/edited' '?? "source/new file"' > "$work/expected"
git status --porcelain > "$work/status"; diff -u "$work/expected" "$work/status"
git add -- source; git commit -qm 'keep my edits'; saved=$(git rev-parse HEAD)
capture "$work/repacked"
[ "$(cat "$work/repacked/scripts/.urd-base")" = "$release" ]; [ ! -e "$work/repacked/data" ]
[ "$(git -C "$work/repacked" rev-list --all --count)" = 1 ]
if git -C "$work/repacked" cat-file -e "$saved" 2>/dev/null; then exit 1; fi
cd "$new"
old_base=$(git -C "$old" rev-parse urd-base)
git fetch -q --no-tags "$old" refs/heads/custom; git switch -qc try-update FETCH_HEAD
git rebase --onto custom "$old_base"; git switch -q custom; git merge -q --ff-only try-update
[ "$(cat docs/guide)" = 'release two' ]; [ "$(cat source/edited)" = 'my edit' ]
[ ! -e source/deleted ]; [ "$(cat 'source/new file')" = 'my addition' ]; [ -z "$(git status --porcelain)" ]
cd "$work/builder"; echo 'upstream edit' > source/edited; capture "$work/conflict"
cd "$work/conflict"; git fetch -q --no-tags "$old" refs/heads/custom; git switch -qc try-update FETCH_HEAD
if git rebase --onto custom "$old_base"; then exit 1; fi
git rebase --abort; git switch -q custom; [ -z "$(git status --porcelain)" ]
[ "$(cat source/edited)" = 'upstream edit' ]; [ "$(git -C "$old" rev-parse HEAD)" = "$saved" ]
[ -f "$old/data/canary" ]; [ ! -e data ]

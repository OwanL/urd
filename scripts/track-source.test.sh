#!/bin/sh
# Disposable upstream and release copies. No network, user Git identity or real profiles.
set -eu
scripts=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd -P)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
cd "$work"
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
export GIT_AUTHOR_NAME=Trial GIT_AUTHOR_EMAIL=trial@example.invalid
export GIT_COMMITTER_NAME=$GIT_AUTHOR_NAME GIT_COMMITTER_EMAIL=$GIT_AUTHOR_EMAIL
up="$work/upstream repo"
git init -q --initial-branch=main "$up"
cd "$up"
mkdir source docs scripts .githooks
cp "$scripts/track-source.sh" "$scripts/capture-source.mjs" scripts/
# Model the tracked marker (100644), not the mode of a Windows host bind mount.
printf '%s\n' '$Format:%H$' > scripts/git-archive-revision
for path in README.md LICENSE AGENTS.md .editorconfig .gitattributes .gitignore Build.cmd \
  'Run Staged Build.cmd' Package.cmd Start.sh Build.sh Package.sh .gitleaks.toml .githooks/hook \
  source/deleted source/edited docs/guide; do printf 'original\n' > "$path"; done
git add . && git commit -qm release
base=$(git rev-parse HEAD)
copy="$work/installed release"
node scripts/capture-source.mjs "$copy"
[ -z "$(git status --porcelain)" ]
printf 'new release\n' > docs/guide
printf 'upstream only\n' > .githooks/hook
git commit -qam update
update=$(git rev-parse HEAD)

cd "$copy"
printf 'my edit\n' > source/edited
rm source/deleted
printf 'my addition\n' > 'source/new file'
mkdir data app && printf 'private\n' > data/canary && touch app/runtime .urd-install unins000.exe Start.exe
printf '%040d\n' 1 > scripts/.urd-base
if sh scripts/track-source.sh "$up" 2>/dev/null; then exit 1; fi
[ ! -e .git ] && [ "$(cat source/edited)" = 'my edit' ] || exit 1
printf '%s\n' "$base" > scripts/.urd-base
sh scripts/track-source.sh "$up"
[ "$(git rev-parse HEAD)" = "$base" ]
[ "$(git rev-parse urd-base)" = "$base" ]
git status --porcelain > "$work/status"
printf '%s\n' ' D source/deleted' ' M source/edited' '?? "source/new file"' > "$work/expected"
diff -u "$work/expected" "$work/status"
if sh scripts/track-source.sh "$up" 2>/dev/null; then exit 1; fi
git add -- source && git commit -qm customization
custom=$(git rev-parse HEAD)
git fetch -q --no-tags upstream "$update"
git switch -qc try-update
git merge -q --no-edit "$update"
[ "$(git rev-parse custom)" = "$custom" ]
git switch -q custom
git merge -q --ff-only try-update
[ "$(cat docs/guide)" = 'new release' ]
[ ! -e .githooks/hook ] && [ ! -e source/deleted ] || exit 1
[ "$(cat source/edited)" = 'my edit' ] && [ "$(cat 'source/new file')" = 'my addition' ] || exit 1
[ -z "$(git status --porcelain)" ]

printf 'conflicting edit\n' > "$up/source/edited"
git -C "$up" commit -qam conflict
before=$(git rev-parse HEAD)
git fetch -q --no-tags upstream main
if git merge --no-edit FETCH_HEAD; then exit 1; fi
git merge --abort
[ "$(git rev-parse HEAD)" = "$before" ] && git merge-base --is-ancestor "$custom" HEAD || exit 1
[ "$(cat source/edited)" = 'my edit' ] && [ "$(cat data/canary)" = private ] || exit 1
[ -z "$(git status --porcelain)" ]
node scripts/capture-source.mjs "$work/repacked"
[ "$(cat "$work/repacked/scripts/.urd-base")" = "$before" ]
[ ! -e "$work/repacked/.git" ] && [ ! -e "$work/repacked/data" ] && [ ! -e "$work/repacked/app" ]

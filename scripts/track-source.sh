#!/bin/sh
# Attach history to a packaged copy without ever checking out its files.
set -eu
fail() { printf '%s\n' "$*" >&2; exit 1; }
[ "$#" = 1 ] || fail 'Usage: sh scripts/track-source.sh <upstream URL or repository path>'
upstream=$1
if [ -d "$upstream" ]; then upstream=$(CDPATH='' cd -- "$upstream" && pwd -P); fi
# Only accept explicit local repositories or HTTPS. Do not run remote helpers supplied as input.
case "$upstream" in /*|https://*) ;; *) fail 'Use an HTTPS URL or an existing local repository.' ;; esac
root=$(CDPATH='' cd -- "$(dirname -- "$0")/.." && pwd -P)
cd "$root"
has_git() { [ -e .git ] || [ -L .git ]; }
has_git && fail 'This copy already has .git; nothing changed.'
command -v git >/dev/null || fail 'Install Git to enable source tracking.'
# Do not let an inherited index, work tree or object store redirect setup into another repo.
for name in $(git rev-parse --local-env-vars); do unset "$name"; done
unset GIT_TEMPLATE_DIR GIT_DEFAULT_HASH
base_file=scripts/.urd-base
[ -f "$base_file" ] && [ ! -L "$base_file" ] || fail 'This copy has no recorded Git base. Use a release with known provenance.'
base=$(cat "$base_file")
case "$base" in *[!0-9a-f]*) fail 'Invalid Git base.' ;; esac
case ${#base} in 40) format=sha1 ;; 64) format=sha256 ;; *) fail 'Invalid Git base.' ;; esac
printf '%s\n' "$base" | cmp -s - "$base_file" || fail 'Invalid Git base.'

work=$(mktemp -d "$root/.urd-track-XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
trap 'exit 1' HUP INT TERM
repo() { git -C "$work" "$@"; }
repo init -q --template= --initial-branch=custom --object-format="$format"
repo remote add upstream "$upstream"
repo fetch --no-tags upstream "$base" || fail 'Cannot fetch this exact base from upstream. Nothing attached.'
[ "$(repo rev-parse --verify 'FETCH_HEAD^{commit}')" = "$base" ] || fail 'Upstream returned a different base.'
repo update-ref refs/heads/custom "$base"
repo update-ref refs/tags/urd-base "$base"

# Keep repo-only paths (e.g. .githooks/) out of the working tree, including on later merges.
repo config core.sparseCheckout true
repo config core.sparseCheckoutCone false
patterns="$work/.git/info/sparse-checkout"
mkdir -p "$work/.git/info"
set -- source/ docs/ scripts/ README.md LICENSE AGENTS.md .editorconfig .gitattributes .gitignore \
  Build.cmd 'Run Staged Build.cmd' Package.cmd Start.sh Build.sh Package.sh
printf '/%s\n' "$@" > "$patterns"
repo read-tree "$base"
set --
while IFS= read -r pattern; do
  path=${pattern#/}
  set -- "$@" ":(top,exclude,literal)${path%/}"
done < "$patterns"
repo ls-files -z -- "$@" > "$work/omitted"
repo update-index --skip-worktree -z --stdin < "$work/omitted"

# Keep private/runtime roots ignored even if the user has edited or removed .gitignore.
printf '%s\n' '/data/' '/app/' '/builds/' '/custom/' '/.tools/' '/staged/' '/Start.exe' \
  '/.urd-install' '/unins[0-9][0-9][0-9].*' '/scripts/.urd-base' > "$work/.git/info/exclude"
has_git && fail 'Another process attached Git; nothing replaced.'
mv -- "$work/.git" "$root/"
printf '%s\n' 'Tracking source on branch custom. Run git status to review existing edits.'

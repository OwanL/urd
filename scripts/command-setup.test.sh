#!/usr/bin/env bash
# Run with a built Linux x64 server directory, not a live installation.
set -euo pipefail
[[ $# == 1 && -x $1/Urd.Server ]] || { echo 'Expected a built server directory.' >&2; exit 2; }
runtime=${DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v dotnet)")")}
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
master="$work/master ' with spaces"
home=$work/home
bin=$home/.local/bin
mkdir -p "$master/source" "$master/app" "$home" "$work/caller"
# Copy the CLI runtime, not the bundled browser and native tools.
cp "$1"/{Urd.Server,*.dll,*.json} "$master/app/"
cp Start.sh "$master/"
touch "$master/source/Urd.slnx" "$master/app/portable"
cd "$work/caller"
run() {
  env -i HOME="$home" SHELL="${shell:-/bin/bash}" PATH="${shell_path:-$work/caller}" DOTNET_ROOT="$runtime" \
    "$master/app/Urd.Server" --cli "$@"
}
# Exercise actual startup discovery, not `source` from an already running shell.
verify_shell() (
  local name=$1 startup probe shell
  shell=$(type -P "$name" || true)
  if [[ -z $shell && $name != bash ]]; then
    printf 'SKIP fresh interactive %s: not on PATH\n' "$name"
    return
  fi
  home="$work/home-$name"
  local -a mode=(-l -i)
  if [[ $name == fish ]]; then
    startup="$home/.config/fish/config.fish"
    mkdir -p "$(dirname "$startup")"
    printf 'set -gx VISUAL nano\n' >"$startup"
    probe='test "$VISUAL" = nano; and test (command -v urd) = "$HOME/.local/bin/urd"; and urd --help'
  else
    [[ $name != bash ]] || mode=(-i)
    startup="$home/.${name}rc"
    mkdir -p "$home"
    printf 'export VISUAL=nano' >"$startup"
    probe='test "$VISUAL" = nano && test "$(command -v urd)" = "$HOME/.local/bin/urd" && urd --help'
  fi
  cp "$startup" "$work/$name.original"
  run setup
  if ! env -i HOME="$home" SHELL="$shell" PATH="$work/caller" TERM=dumb DOTNET_ROOT="$runtime" \
      "$shell" "${mode[@]}" -c "$probe" >"$work/stdout" 2>"$work/stderr" || ! grep -q '^Usage: urd ' "$work/stdout"; then
    printf 'Fresh interactive %s did not find the registered command.\n' "$name" >&2
    cat "$work/stderr" >&2
    return 1
  fi
  run remove
  cmp "$startup" "$work/$name.original"
  [[ ! -e $home/.local/bin/urd ]]
  printf 'PASS fresh interactive %s startup, lookup and removal\n' "$name"
)
reject() {
  local status=0
  run "$@" 2>"$work/error" || status=$?
  [[ $status == 1 ]]
}
printf 'export VISUAL=nano' >"$home/.bashrc"
cp "$home/.bashrc" "$work/original"
shell=/bin/unknown reject setup
[[ ! -e $bin ]]
ln -s "$work/original" urd
reject setup
unlink urd
run setup
cp "$home/.bashrc" "$work/installed"
cp "$bin/urd" "$work/shim"
# A plain exec must preserve cwd, literal arguments and the runtime exit status.
mv "$master/app/Urd.Server" "$work/server"
cat >"$master/app/Urd.Server" <<'STUB'
#!/bin/bash
[[ $PWD == "$CALLER" && $# == 4 && $1 == --cli && $2 == 'two words' && $3 == '' && $4 == '$HOME' ]] || exit 1
exit 37
STUB
chmod +x "$master/app/Urd.Server"
status=0
CALLER=$PWD "$bin/urd" 'two words' '' '$HOME' || status=$?
[[ $status == 37 ]]
mv "$work/server" "$master/app/Urd.Server"
# Resume after publishing the shim but before the shell edit.
cp "$bin/.urd-setup" "$work/receipt"
sed -i 's/"Installing":false/"Installing":true/' "$bin/.urd-setup"
grep -q '"Installing":true' "$bin/.urd-setup"
cp "$work/original" "$home/.bashrc"
run setup
cmp "$bin/.urd-setup" "$work/receipt"
cmp "$home/.bashrc" "$work/installed"
rm "$bin/urd"
run setup
cmp "$bin/urd" "$work/shim"
cmp "$home/.bashrc" "$work/installed"
# An unchanged legacy command may be migrated, not treated as a foreign collision.
(
  home=$work/legacy-home
  old=$work/legacy
  mkdir -p "$old" "$home"
  cp -r "$master/app" "$old/app"
  master=$old run setup
  rm "$home/.local/bin/.urd-target"
  printf "#!/bin/sh\nexec '%s' --cli \"\$@\"\n" "$old/app/Urd.Server" >"$home/.local/bin/urd"
  run setup
  cmp "$home/.local/bin/urd" "$work/shim"
  [[ $(cat "$home/.local/bin/.urd-target") == "$old/app/Urd.Server" ]]
)
for name in bash zsh fish; do verify_shell "$name"; done
cp "$bin/.urd-target" "$work/target"
echo change >>"$bin/.urd-target"
reject remove
reject setup
cmp "$bin/urd" "$work/shim"
cp "$work/target" "$bin/.urd-target"
echo change >>"$bin/urd"
reject remove
cmp "$home/.bashrc" "$work/installed"
cp "$work/shim" "$bin/urd"
# Setup ended its block with a newline. Appending a command needs no extra blank line.
printf 'export EDITOR=vim\n' >>"$home/.bashrc"
printf '\nexport EDITOR=vim\n' >>"$work/original"
run remove
cmp "$home/.bashrc" "$work/original"
[[ ! -e $bin/urd && ! -e $bin/.urd-target ]]
# A shell that already inherited our old block must not suppress its reinstallation.
shell_path="$bin:$work/caller" run setup
cmp <(grep 'Urd command' "$work/installed") <(grep 'Urd command' "$home/.bashrc")
# Resume after the shell edit but before unlinking the command.
sed -i 's/"Installing":false/"Installing":true/; s/"Removed":false/"Removed":true/' "$bin/.urd-setup"
cp "$work/original" "$home/.bashrc"
run setup
grep -q '"Removed":false' "$bin/.urd-setup"
grep -q 'Urd command' "$home/.bashrc"
run remove
[[ ! -e $bin/urd && ! -e $bin/.urd-target ]]
rm "$home/.bashrc"
run setup
[[ -f $home/.bashrc && $(cat "$bin/.urd-target") == "$master/app/Urd.Server" ]]
mkdir -p "$master/builds/child"
mv "$master/app" "$master/builds/child/app"
# A moved target can be repaired, while a valid target is preserved by explicit setup.
master="$master/builds/child" run setup
[[ -x $bin/urd && $(cat "$bin/.urd-target") == "$master/builds/child/app/Urd.Server" ]]
cp -r "$master/builds/child/app" "$master/app"
run setup
[[ $(cat "$bin/.urd-target") == "$master/builds/child/app/Urd.Server" ]]
rm -r "$master/app"

# Check the launcher's intent separately, without opening a profile or starting a server.
cd "$master"
mkdir app
cat >app/Urd.Server <<'STUB'
#!/bin/bash
[[ " $* " == *" --portable "* ]] || exit 2
[[ ${URD_PORTABLE_START:-} != $$ ]] || echo setup >intent
printf '{"event":"urd-ready","origin":"http://127.0.0.1:45678"}\n'
STUB
chmod 700 app/Urd.Server
launch() {
  local expected=$1
  shift
  : >intent
  env -i HOME="$home" TMPDIR="$work" PATH=/usr/bin:/bin URD_SKIP_CLI_SETUP="${skip:-}" \
    bash ./Start.sh --no-open "$@" | cat >output
  [[ $(cat intent) == "$expected" && $(cat output) == http://127.0.0.1:45678 ]]
}
launch setup
touch app/portable
launch setup
skip=1 launch ''
launch '' --isolated-profile
launch '' --data-root "$home/.local/share/urd/profile"
: >intent
env -i HOME="$home" TMPDIR="$work" PATH=/usr/bin:/bin URD_HOST_MANAGED=1 \
  bash ./Start.sh --no-open | cat >output
[[ ! -s intent && $(cat output) == http://127.0.0.1:45678 ]]

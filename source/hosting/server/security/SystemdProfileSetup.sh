#!/bin/bash
# Run as root via the generated command, not from a writable application checkout.
set -Eeuf -o pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
export LC_ALL=C
umask 077

fail() { echo "Urd profile setup: $*" >&2; exit 1; }
[[ $EUID == 0 ]] || fail 'Run this command as root.'
[[ $# == 1 && $1 =~ ^[A-Za-z0-9][A-Za-z0-9_.-]*\.service$ && ${#1} -le 200 ]] || fail 'Expected one ordinary, unescaped system .service unit name.'
unit=$1
credential=urd-profile-key-v1
base=/etc/urd/profile-credentials
cipher=$base/$unit.cred
reservation=$base/$unit.reserved
dropdir=/etc/systemd/system/$unit.d
dropin=$dropdir/90-urd-profile-key.conf

version=$(systemd-creds --version | sed -n '1s/^systemd \([0-9][0-9]*\).*/\1/p')
[[ $version =~ ^[0-9]{1,4}$ ]] || fail 'Cannot determine the systemd version.'
version=$((10#$version))
(( version >= 250 )) || fail 'systemd 250 or newer is required.'

# All configuration and output path components must be root-owned and not writable
# by other users. Reject symlinks rather than following them in managed paths.
secure_path() {
  local path=$1 type=$2 uid mode
  [[ ! -L $path && -e $path ]] || fail "Missing or symlinked path: $path"
  [[ $type != dir || -d $path ]] || fail "Not a directory: $path"
  [[ $type != file || -f $path ]] || fail "Not a regular file: $path"
  uid=$(stat -c %u -- "$path")
  mode=$(stat -c %a -- "$path")
  [[ $uid == 0 && $mode =~ ^[0-7]+$ ]] || fail "Not root-owned: $path"
  (( (8#$mode & 0022) == 0 )) || fail "Writable by others: $path"
}
ensure_dir() {
  local path=$1
  if [[ ! -e $path && ! -L $path ]]; then
    mkdir -m 700 -- "$path" || [[ -d $path && ! -L $path ]] || fail "Cannot create directory: $path"
  fi
  secure_path "$path" dir
}
secure_path / dir
secure_path /etc dir
secure_path /etc/systemd dir
secure_path /etc/systemd/system dir
ensure_dir /etc/urd
ensure_dir "$base"
# A lock in a root-only directory avoids the symlink and replacement hazards of
# a lock in a shared temporary directory. Never delete the lock file.
lock=$base/.setup.lock
if [[ -L $lock ]]; then fail "Symlinked lock: $lock"; fi
exec 9>>"$lock"
secure_path "$lock" file
flock -x 9

show() { systemctl --system show --value --property="$1" -- "$unit"; }
[[ $(show LoadState) == loaded ]] || fail 'Unit is not loaded.'
[[ $(show NeedDaemonReload) == no ]] || fail 'Unit configuration has changed on disk; reload systemd and review it before retrying.'
[[ $(show Id) == "$unit" ]] || fail 'Unit name is an alias or is not canonical.'
[[ $(show Type) != oneshot ]] || fail 'Oneshot services are not supported.'
user=$(show User)
[[ -n $user && $user != root && $user != 0 ]] || fail 'Service must specify a non-root User=.'
uid=$(id -u -- "$user") || fail 'Service user does not exist.'
[[ $uid != 0 ]] || fail 'Service user resolves to root.'
[[ $(show DynamicUser) == no ]] || fail 'DynamicUser services are not supported.'
[[ -z $(show EnvironmentFiles) ]] || fail 'EnvironmentFile= requires manual review; refusing setup.'
[[ $(show UnsetEnvironment) != *URD_SYSTEMD_PROFILE_KEY* ]] || fail 'UnsetEnvironment conflicts with profile-key mode.'

# systemctl show does not reliably render these structured D-Bus properties.
# Inspect their bus signatures and counts instead; do not print credential data.
object=$(busctl --system call org.freedesktop.systemd1 /org/freedesktop/systemd1 org.freedesktop.systemd1.Manager GetUnit s "$unit")
[[ $object =~ ^o\ \"(/org/freedesktop/systemd1/unit/[A-Za-z0-9_]+)\"$ ]] || fail 'Cannot identify the unit on the system bus.'
object=${BASH_REMATCH[1]}
credential_property() {
  busctl --system get-property org.freedesktop.systemd1 "$object" org.freedesktop.systemd1.Service "$1"
}
for property in LoadCredential SetCredential SetCredentialEncrypted; do
  signature='a(say) 0'
  [[ $property != LoadCredential ]] || signature='a(ss) 0'
  credential_property "$property" | grep -Fqx -- "$signature" || fail "Existing or unreadable $property requires manual review."
done
existing=$(credential_property LoadCredentialEncrypted) || fail 'Cannot inspect encrypted credentials.'
[[ $existing == 'a(ss) 0' || $existing == "a(ss) 1 \"$credential\" \"$cipher\"" ]] || fail 'Existing encrypted credentials require manual review.'
if [[ $existing != 'a(ss) 0' ]]; then
  [[ -f $dropin && ! -L $dropin ]] || fail 'Profile credential is configured outside the managed drop-in.'
fi
if (( version >= 254 )); then
  credential_property ImportCredential | grep -Fqx 'as 0' || fail 'Existing or unreadable ImportCredential requires manual review.'
fi
environment=$(show Environment)
for assignment in $environment; do
  if [[ $assignment == URD_SYSTEMD_PROFILE_KEY=* ]]; then
    [[ $assignment == URD_SYSTEMD_PROFILE_KEY=1 ]] || fail 'Conflicting profile-key environment.'
    [[ -f $dropin && ! -L $dropin ]] || fail 'Profile-key mode is already configured outside the managed drop-in.'
  fi
done

# Require root-controlled source files for the currently loaded unit. Checking
# every original component rejects symlinks, including package-managed ones.
check_config_path() {
  local path=$1 component= part
  local -a parts
  [[ $path == /* && $path != *' '* ]] || fail 'Unsupported unit configuration path.'
  IFS=/ read -r -a parts <<< "$path"
  for part in "${parts[@]}"; do
    [[ -n $part ]] || continue
    component+=/$part
    secure_path "$component" any
  done
  secure_path "$path" file
}
fragment=$(show FragmentPath)
[[ -n $fragment ]] || fail 'Unit has no fragment.'
check_config_path "$fragment"
read -r -a config_dropins <<< "$(show DropInPaths)"
for path in "${config_dropins[@]}"; do check_config_path "$path"; done

ensure_dir "$dropdir"
expected=$(mktemp "$dropdir/.urd-profile-key.XXXXXXXX")
tmpcipher=
restart_attempted=false
cleanup() {
  local status=$?
  set +e
  # Remove only the inode linked by this invocation, never a replacement.
  if (( status != 0 )) && [[ $restart_attempted == false && ! -L $dropin && $dropin -ef $expected ]]; then
    if rm -f -- "$dropin"; then
      sync -f "$dropdir" || echo 'Urd profile setup: Could not sync drop-in removal.' >&2
      systemctl --system daemon-reload || echo 'Urd profile setup: Could not reload systemd after drop-in removal; manual recovery required.' >&2
    else
      echo 'Urd profile setup: Could not remove the new drop-in; manual recovery required.' >&2
    fi
  fi
  rm -f -- "$expected" ${tmpcipher:+"$tmpcipher"}
  exit "$status"
}
trap cleanup EXIT
printf '[Service]\nEnvironment=URD_SYSTEMD_PROFILE_KEY=1\nLoadCredentialEncrypted=%s:%s\n' "$credential" "$cipher" > "$expected"
if [[ -e $dropin || -L $dropin ]]; then
  secure_path "$dropin" file
  cmp -s -- "$expected" "$dropin" || fail 'Managed drop-in differs; refusing to overwrite it.'
  [[ -e $cipher && ! -L $cipher ]] || fail 'Managed drop-in exists without ciphertext; manual recovery required.'
fi
if [[ -e $reservation || -L $reservation ]]; then secure_path "$reservation" file; fi
if [[ -e $cipher || -L $cipher ]]; then
  secure_path "$cipher" file
  if [[ ! -e $reservation ]]; then
    ( set -o noclobber; : > "$reservation" ) || fail 'Could not reserve this unit.'
    sync -f "$reservation"
    sync -f "$base"
  fi
else
  [[ ! -e $reservation ]] || fail 'A previous attempt did not finish creating ciphertext; manual recovery required.'
  # Persist the reservation before generating any key. Never retry generation
  # automatically after a partial failure, even if no ciphertext was installed.
  ( set -o noclobber; : > "$reservation" ) || fail 'Could not reserve this unit.'
  sync -f "$reservation"
  sync -f "$base"
  tmpcipher=$(mktemp "$base/.cipher.XXXXXXXX")
  head -c 32 /dev/urandom | systemd-creds encrypt --with-key=host --name="$credential" - - > "$tmpcipher" || fail 'Encryption failed; manual recovery required.'
  chmod 600 "$tmpcipher"
  sync -f "$tmpcipher"
  ln -- "$tmpcipher" "$cipher" || fail 'Ciphertext already exists; refusing to overwrite it.'
  sync -f "$base"
  rm -f -- "$tmpcipher"
  tmpcipher=
fi
chmod 600 "$cipher"
sync -f "$cipher"
sync -f "$base"
# Do not expose decrypted bytes to a file, terminal, variable or log.
length=$(systemd-creds decrypt --name="$credential" "$cipher" - | wc -c) || fail 'Ciphertext verification failed.'
[[ $length =~ ^[[:space:]]*32[[:space:]]*$ ]] || fail 'Ciphertext does not contain a 32-byte key.'
if [[ ! -e $dropin && ! -L $dropin ]]; then
  chmod 600 "$expected"
  sync -f "$expected"
  ln -- "$expected" "$dropin" || fail 'Drop-in already exists; refusing to overwrite it.'
fi
sync -f "$dropdir"
systemctl --system daemon-reload
[[ $(credential_property LoadCredentialEncrypted) == "a(ss) 1 \"$credential\" \"$cipher\"" ]] || fail 'Effective encrypted credential differs after reload; Urd was not restarted.'
[[ $(show UnsetEnvironment) != *URD_SYSTEMD_PROFILE_KEY* ]] || fail 'Effective environment removes profile-key mode; Urd was not restarted.'
mode_set=false
environment=$(show Environment)
for assignment in $environment; do
  if [[ $assignment == URD_SYSTEMD_PROFILE_KEY=* ]]; then
    [[ $assignment == URD_SYSTEMD_PROFILE_KEY=1 ]] || fail 'Effective profile-key mode differs; Urd was not restarted.'
    mode_set=true
  fi
done
[[ $mode_set == true ]] || fail 'Effective profile-key mode is missing; Urd was not restarted.'
restart_attempted=true
systemctl --system restart -- "$unit"
echo "Service credential and configuration installed; $unit restarted. Verify storage in Urd."

#!/usr/bin/env bash
# Zig supplies both the linker and glibc stubs. The supervisor already needs glibc 2.36 for pidfd_open.
set -euo pipefail
args=()
for arg; do
  # The SDK passes both -pie and -Wl,-pie. Zig accepts only the driver spelling.
  if [[ $arg != -Wl,-pie ]]; then args+=("$arg"); fi
done
exec zig cc -target x86_64-linux-gnu.2.36 -s "${args[@]}"

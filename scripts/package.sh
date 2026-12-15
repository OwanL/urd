#!/usr/bin/env bash
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd -P)
source "$root/scripts/unix-build-tools.sh"
use_build_tools "$root/source"
exec node "$root/scripts/package.mjs" "$@"

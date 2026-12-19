#!/bin/bash
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"
case "$(uname -s):$(uname -m)" in
  Darwin:arm64) rid=osx-arm64 ;;
  Darwin:x86_64) rid=osx-x64 ;;
  Linux:aarch64) rid=linux-arm64 ;;
  Linux:x86_64) rid=linux-x64 ;;
  *) rid=unsupported ;;
esac
export GENESIS_CONTENT="${GENESIS_CONTENT:-$root/content/core}"
server="$root/artifacts/server/$rid/Genesis.Server"
if [[ -x "$server" && "${GENESIS_FROM_SOURCE:-0}" != 1 ]]; then
  exec "$server" "$@"
fi
exec dotnet run --project src/Genesis.Server/Genesis.Server.csproj -c Release --no-launch-profile -- "$@"

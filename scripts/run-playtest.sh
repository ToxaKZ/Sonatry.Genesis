#!/bin/bash
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"
mkdir -p "$root/artifacts/logs"
case "$(uname -s):$(uname -m)" in
  Darwin:arm64) target=osx-arm64 ;;
  Darwin:x86_64) target=osx-x64 ;;
  *) echo "This playtest script runs the macOS player." >&2; exit 1 ;;
esac
app="${GENESIS_CLIENT_APP:-$root/artifacts/client/$target/release/Sonatry Genesis.app}"
client="$app/Contents/MacOS/Sonatry Genesis"
if [[ ! -x "$client" ]]; then
  echo "Run scripts/build-speech.sh and scripts/build-client.sh first." >&2
  exit 1
fi
url="http://127.0.0.1:${GENESIS_HTTP_PORT:-5077}"
server_pid=
cleanup() {
  if [[ -n "$server_pid" ]]; then
    kill "$server_pid" 2>/dev/null || true
    wait "$server_pid" 2>/dev/null || true
  fi
}
trap cleanup EXIT
if ! curl -fsS "$url/health/ready" >/dev/null 2>&1; then
  scripts/start-server.sh > "$root/artifacts/logs/playtest-server.log" 2>&1 &
  server_pid=$!
  for attempt in {1..60}; do
    if curl -fsS "$url/health/ready" >/dev/null 2>&1; then break; fi
    if ! kill -0 "$server_pid" 2>/dev/null; then
      cat "$root/artifacts/logs/playtest-server.log" >&2
      exit 1
    fi
    sleep 0.2
  done
fi
curl -fsS "$url/health/ready" >/dev/null
"$client" -genesisServer "$url" -genesisPreset "${GENESIS_LINK_PRESET:-standard}" -logFile "$root/artifacts/logs/playtest-client.log" "$@"

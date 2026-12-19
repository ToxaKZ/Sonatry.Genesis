#!/bin/bash
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"
mkdir -p "$root/artifacts/logs"
dotnet build -c Release > "$root/artifacts/logs/network-build.log"
stage="$(mktemp -d "$root/artifacts/.network-content-XXXXXX")"
cp -R "$root/content/core/." "$stage/"
http_port="${GENESIS_SMOKE_HTTP_PORT:-5167}"
udp_port="${GENESIS_SMOKE_UDP_PORT:-5168}"
server="$root/src/Genesis.Server/bin/Release/net10.0/Genesis.Server.dll"
cli="$root/tools/Genesis.HeadlessClient/bin/Release/net10.0/Genesis.HeadlessClient.dll"
log_name="network"
if [[ "${1:-}" == "--offline" ]]; then
  log_name="network-offline"
  export GENESIS_OPENAI_KEY_FILE="$stage/no-key"
  unset OPENAI_API_KEY
elif [[ "${1:-}" == "--synthetic" ]]; then
  log_name="synthetic-playtest"
fi
GENESIS_HTTP_PORT="$http_port" GENESIS_UDP_PORT="$udp_port" GENESIS_CONTENT="$stage" \
  dotnet "$server" > "$root/artifacts/logs/$log_name-server.log" 2>&1 &
game_pid=$!
cleanup() {
  kill "$game_pid" 2>/dev/null || true
  wait "$game_pid" 2>/dev/null || true
  rm -rf -- "$stage"
}
trap cleanup EXIT
url="http://127.0.0.1:$http_port"
for attempt in {1..50}; do
  if curl -fsS "$url/health/ready" >/dev/null 2>&1; then break; fi
  if ! kill -0 "$game_pid" 2>/dev/null; then
    cat "$root/artifacts/logs/$log_name-server.log" >&2
    exit 1
  fi
  sleep 0.2
done
curl -fsS "$url/health/ready" >/dev/null
if [[ "${1:-}" == "--offline" ]]; then
  dotnet "$cli" --url "$url" --offline 2>&1 | tee "$root/artifacts/logs/network-offline.log"
elif [[ "${1:-}" == "--synthetic" ]]; then
  speech_result="${2:-}"
  if [[ -z "$speech_result" ]]; then
    speech_result="$(python3 "$root/scripts/make-synthetic-speech.py")"
  fi
  dotnet "$cli" --url "$url" --synthetic "$speech_result" \
    --report "$root/artifacts/logs/synthetic-playtest.json" 2>&1 | tee "$root/artifacts/logs/synthetic-playtest.log"
else
  dotnet "$cli" --url "$url" --content "$stage" 2>&1 | tee "$root/artifacts/logs/network-smoke.log"
  dotnet "$cli" --url "$url" --loss 2>&1 | tee "$root/artifacts/logs/network-loss.log"
fi

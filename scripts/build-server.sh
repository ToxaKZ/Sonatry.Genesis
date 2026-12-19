#!/bin/bash
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
case "$(uname -s):$(uname -m)" in
  Darwin:arm64) native=osx-arm64 ;;
  Darwin:x86_64) native=osx-x64 ;;
  Linux:aarch64) native=linux-arm64 ;;
  Linux:x86_64) native=linux-x64 ;;
  *) echo "Specify a .NET runtime identifier." >&2; native= ;;
esac
rid="${1:-$native}"
: "${rid:?Specify a .NET runtime identifier}"
mkdir -p "$root/artifacts/logs"
cd "$root"
dotnet publish src/Genesis.Server/Genesis.Server.csproj -c Release -r "$rid" --self-contained true \
  -o "$root/artifacts/server/$rid" 2>&1 | tee "$root/artifacts/logs/publish-$rid.log"

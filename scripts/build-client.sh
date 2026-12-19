#!/bin/sh
set -eu

root=$(CDPATH='' cd -- "$(dirname -- "$0")/.." && pwd)
project="$root/client/Genesis.Unity"
target=${1:-osx-arm64}
version=$(awk '/^m_EditorVersion:/ { print $2; exit }' "$project/ProjectSettings/ProjectVersion.txt")

case "$target" in
    osx-arm64) name='Sonatry Genesis.app'; unity_target=StandaloneOSX ;;
    win-x64) name='Sonatry Genesis.exe'; unity_target=StandaloneWindows64 ;;
    *) printf 'Usage: %s [osx-arm64|win-x64]\n' "$0" >&2; exit 2 ;;
esac

destination=${GENESIS_CLIENT_OUTPUT_DIR:-"$root/artifacts/client/$target/release"}
log="$root/artifacts/logs/unity-$target.log"
mkdir -p "$destination" "$(dirname -- "$log")"
output="$(cd "$destination" && pwd)/$name"

if [ "$target" = osx-arm64 ]; then
    "$root/scripts/build-speech.sh"
fi

if [ -n "${GENESIS_UNITY_EDITOR:-}" ]; then
    "$GENESIS_UNITY_EDITOR" -batchmode -quit -nographics -projectPath "$project" \
        -buildTarget "$unity_target" -logFile "$log" -executeMethod Genesis.Editor.GenesisBuild.Build \
        -genesisTarget "$target" -genesisOutput "$output"
else
    unity run "$project" --editor-version "$version" --timeout 600 --no-tail --log-file "$log" -- \
        -nographics -buildTarget "$unity_target" -executeMethod Genesis.Editor.GenesisBuild.Build \
        -genesisTarget "$target" -genesisOutput "$output"
fi

if [ "$target" = osx-arm64 ]; then
    if ! codesign --verify --deep --strict "$output"; then
        codesign --force --sign - "$output"
        codesign --verify --deep --strict "$output"
    fi
fi

printf '%s\n%s\n' "$output" "$log"

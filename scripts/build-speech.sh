#!/usr/bin/env bash
set -euo pipefail

genesis_root="$(cd "$(dirname "$0")/.." && pwd)"
sonatry_root="$(dirname "$genesis_root")/Sonatry"
sonatry_local="$sonatry_root/.local"
sonatry_core="$sonatry_root/Sources/Sonatry.Core"
sonatry_unity="$sonatry_root/Sources/Sonatry.Unity"
unity_project="$genesis_root/client/Genesis.Unity"
speech_output="$genesis_root/artifacts/speech"
speech_stage="$unity_project/Assets/StreamingAssets/Sonatry"
radio_resources="$unity_project/Assets/Genesis/Speech/Resources/GenesisRadio"
speech_model="${1:-${GENESIS_SONATRY_MODEL:-$sonatry_local/models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8}}"

mkdir -p "$speech_output"
if [[ -z "${CARGO_HOME:-}" && -d "$sonatry_local/vnext/toolchains/cargo/registry" ]]; then
  export CARGO_HOME="$sonatry_local/vnext/toolchains/cargo"
fi
SONATRY_SHERPA_NATIVE_DIR="${GENESIS_SHERPA_NATIVE_DIR:-${SONATRY_SHERPA_NATIVE_DIR:-}}" \
  "$sonatry_unity/scripts/build-runtime.sh" "$unity_project" "$speech_model" 2>&1 | tee "$speech_output/build.log"

if [[ "$(uname -s)" == Darwin ]]; then
  mkdir -p "$radio_resources"
  render_radio() {
    local cue_name="$1" cue_text="$2"
    /usr/bin/say -v Milena -r 175 -o "$speech_output/$cue_name.aiff" "$cue_text"
    afconvert -f WAVE -d LEI16@24000 -c 1 "$speech_output/$cue_name.aiff" "$speech_output/$cue_name.wav"
    cp "$speech_output/$cue_name.wav" "$radio_resources/$cue_name.wav"
  }
  render_radio freeze "Группа заморожена."
  render_radio shot "Залп."
  render_radio immune "Цель устойчива к заморозке."
  render_radio support "Опора разрушена."
  render_radio accepted "Принято."
  python3 "$genesis_root/scripts/render-tower-sounds.py" "$(dirname "$radio_resources")"
  runtime_files=(sonatry-speech libsherpa-onnx-c-api.dylib libonnxruntime.dylib)
else
  runtime_files=(sonatry-speech.exe sherpa-onnx-c-api.dll onnxruntime.dll)
fi

(
  for runtime_file in "${runtime_files[@]}"; do
    shasum -a 256 "$speech_stage/$runtime_file"
  done
  shasum -a 256 "$speech_stage/model/"*
) > "$speech_output/staged.sha256"
(
  cd "$sonatry_core"
  printf '%s\n' "$PWD"
  shasum -a 256 Cargo.toml Cargo.lock
  find crates/core crates/types crates/audio-wav crates/segmentation-fixed crates/asr-parakeet crates/sherpa-runtime \
    -type f \( -name '*.rs' -o -name Cargo.toml -o -name c-api.h \) | LC_ALL=C sort | while IFS= read -r source_file; do
    shasum -a 256 "$source_file"
  done
) > "$speech_output/sonatry-source.sha256"

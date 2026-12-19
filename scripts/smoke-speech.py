#!/usr/bin/env python3
"""Run Sonatry.Unity's WAV check against the staged game runtime."""
import os
import sys
from pathlib import Path

root = Path(__file__).resolve().parent.parent
stage = root / "client/Genesis.Unity/Assets/StreamingAssets/Sonatry"
check = root.parent / "Sonatry/Sources/Sonatry.Unity/scripts/smoke-speech.py"
worker = stage / ("sonatry-speech.exe" if os.name == "nt" else "sonatry-speech")

if __name__ == "__main__":
    os.execv(sys.executable, [sys.executable, str(check), "--worker", str(worker),
                              "--model", str(stage / "model"), *sys.argv[1:]])

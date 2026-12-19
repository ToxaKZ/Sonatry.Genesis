#!/usr/bin/env python3
"""Render the original GENESIS tower attacks for Unity."""

import argparse
from array import array
import math
from pathlib import Path
import random
import sys
import wave

RATE = 24_000
TAU = 2 * math.pi


def low_pass(signal, hz):
    weight = 1 - math.exp(-TAU * hz / RATE)
    state = 0.0
    output = []
    for sample in signal:
        state += weight * (sample - state)
        output.append(state)
    return output


def band_pass(signal, low, high):
    low_end = low_pass(signal, low)
    return low_pass([sample - bass for sample, bass in zip(signal, low_end)], high)


def normalize(signal, peak):
    scale = peak / max(max(map(abs, signal)), 1e-9)
    return [sample * scale for sample in signal]


def export_wave(path, signal, peak):
    signal = normalize(signal, peak)
    edge = min(round(RATE * 0.006), len(signal) // 2)
    for index in range(edge):
        fade = 0.5 - 0.5 * math.cos(math.pi * index / edge)
        signal[index] *= fade
        signal[-index - 1] *= fade
    pcm = array("h", (round(sample * 32767) for sample in signal))
    if sys.byteorder != "little":
        pcm.byteswap()
    path.parent.mkdir(parents=True, exist_ok=True)
    with wave.open(str(path), "wb") as stream:
        stream.setparams((1, 2, RATE, len(pcm), "NONE", "not compressed"))
        stream.writeframes(pcm.tobytes())


def sweep(time, start, end, seconds):
    change = (end - start) / seconds
    return math.sin(TAU * (start * time + change * time * time / 2))


def tower_sound(tower, seconds, seed):
    length = round(RATE * seconds)
    rng = random.Random(seed)
    raw_noise = [rng.uniform(-1, 1) for _ in range(length)]
    low_noise = low_pass(raw_noise, 560)
    high_noise = band_pass(raw_noise, 900, 5500)
    sound = []
    for i, (bass, hiss) in enumerate(zip(low_noise, high_noise)):
        time = i / RATE
        portion = time / seconds
        if tower == "thunder":
            body = sweep(time, 94, 39, seconds) * math.exp(-time * 9)
            attack = 1.45 * bass * math.exp(-time * 18) + 0.75 * hiss * math.exp(-time * 64)
            sample = 0.72 * body + attack
        elif tower == "frost":
            chime = (sweep(time, 1900, 1080, seconds) + 0.54 * sweep(time, 2841, 1890, seconds)
                     + 0.24 * sweep(time, 4490, 3007, seconds))
            sample = (0.47 * chime * (1 - math.exp(-95 * time)) * math.exp(-8.5 * time)
                      + 0.62 * hiss * math.exp(-20 * time))
        elif tower == "vortex":
            swelling = portion ** 1.7 * (1 - portion) ** 0.7
            spin = sweep(time, 115, 900, seconds) + 0.52 * sweep(time, 227, 1786, seconds)
            texture = (0.55 + 0.45 * math.sin(TAU * 34 * time)) * (1.6 * bass + 0.36 * hiss)
            sample = swelling * (0.73 * spin + texture)
            release = time - 0.51
            if release > 0:
                sample += 0.35 * sweep(release, 152, 67, 0.16) * math.exp(-21 * release)
        else:
            pressure = (1 - math.exp(-120 * time)) * math.exp(-2.9 * time) * (1 - portion ** 3)
            stutter = 0.72 + 0.2 * math.sin(TAU * 27 * time) + 0.08 * math.sin(TAU * 49 * time)
            crackle = 1.6 * hiss * abs(hiss) ** 2
            sample = pressure * (stutter * (1.35 * bass + 0.72 * hiss) + crackle)
        sound.append(sample)
    return sound


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("resources", type=Path)
    args = parser.parse_args()
    for tower, seconds, seed in [("thunder", 0.50, 19), ("frost", 0.54, 107),
                                 ("vortex", 0.68, 71), ("spark", 0.43, 53)]:
        export_wave(args.resources / "GenesisBattle" / (tower + ".wav"), tower_sound(tower, seconds, seed), 0.66)


if __name__ == "__main__":
    main()

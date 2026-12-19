#!/usr/bin/env python3
"""Generate the local Russian playtest WAVs and run the packaged Sonatry adapter."""
import argparse
import json
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ROOT_ARTIFACTS = ROOT / "artifacts/speech"
AUDIO = ROOT_ARTIFACTS / "synthetic-session"
APP = ROOT / "artifacts/client/osx-arm64/release/Sonatry Genesis.app"

COMMANDS = [
    ("Построй Гром", None),
    ("Альфа двенадцать", None),
    ("Да", None),
    ("Назови Тоха", None),
    ("Подтверждаю", None),
    ("Построй Мороз в A11, назови Иней", "Построй Мороз в Альфа одиннадцать, назови Иней."),
    ("Да", None),
    ("Построй Воронка в B11, назови Омут", "Построй Воронка в Браво одиннадцать, назови Омут."),
    ("Да", None),
    ("Когда у Омута трое врагов, Омут стяни их. Иней заморозь тех, кого стянул Омут. Тоха стреляй по этой группе после заморозки Инеем", None),
    ("Да", None),
    ("Покажи тактику Тохи", None),
    ("Тоха, стреляй в D6 восемь секунд", "Тоха, стреляй в Дельта шесть восемь секунд."),
    ("Подтверждаю", None),
    ("Нет, не стреляй по боссу", None),
    ("Подключи радио всех", None),
    ("Построй Казарма в C5, назови Север", "Построй Казарма в Чарли пять, назови Север."),
    ("Да", None),
    ("Казарма Север, создай пехотинца", None),
    ("Да", None),
]
SETUP = ["Собери колоду Гром, Мороз, Воронка, Казарма, Пехотинец и Танк", "Да"]
RETRIES = {
    6: ("Построй башню Мороз в секторе Альфа одиннадцать с позывным И́ней.", 135),
    10: ("Тактика. Когда в зоне Воронки трое врагов, Воронка стягивает группу. После стягивания Мороз замораживает группу. "
         "После заморозки Гром стреляет по этой группе.", 145),
    13: ("Тоха, стреляй в сектор Дельта шесть восемь секунд.", 124),
}
AFTER = ["Покажи сектор Альфа двенадцать", "Начни волну"]


def render(entry):
    identifier, label, expected, text, tempo = entry
    aiff = AUDIO / f"{label}.aiff"
    wav = AUDIO / f"{label}.wav"
    subprocess.run(["/usr/bin/say", "-v", "Milena", "-r", str(tempo), "-o", str(aiff), text], check=True)
    subprocess.run(["/usr/bin/afconvert", "-f", "WAVE", "-d", "LEI16@16000", "-c", "1", str(aiff), str(wav)], check=True)
    return identifier, label, expected, wav


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, default=APP)
    args = parser.parse_args()
    AUDIO.mkdir(exist_ok=True, parents=True)
    bundle = args.app / "Contents/Resources/Data/StreamingAssets/Sonatry"
    entries = [(index, f"{index:02}", expected, spoken or expected + ".", 145)
               for index, (expected, spoken) in enumerate(COMMANDS, 1)]
    entries.extend((index, f"setup-{index}", text, text + ".", 145) for index, text in enumerate(SETUP, 1))
    entries.extend((index, f"retry-{index}", COMMANDS[index - 1][0], text, tempo)
                   for index, (text, tempo) in RETRIES.items())
    entries.extend((index, f"after-{index}", text, text + ".", 140) for index, text in enumerate(AFTER, 1))
    with ThreadPoolExecutor(max_workers=4) as pool:
        rendered = list(pool.map(render, entries))
    completed = subprocess.run([sys.executable, ROOT / "scripts/smoke-speech.py",
                                "--worker", bundle / "sonatry-speech", "--model", bundle / "model",
                                *(entry[3] for entry in rendered)], check=True, capture_output=True, text=True)
    voice = json.loads(completed.stdout)
    report = {"setup": [], "results": [], "retries": [], "after": [], "prepareMs": voice["prepareMs"]}
    for (index, label, expected, wav), result in zip(rendered, voice["results"]):
        group = label.partition("-")[0]
        key = {"setup": "setup", "retry": "retries", "after": "after"}.get(group, "results")
        report[key].append({"id": index, "expected": expected, "wav": str(wav),
                            "text": result["text"], "asrMs": result["recognitionMs"]})
    output = ROOT_ARTIFACTS / "synthetic-voice-only.json"
    output.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(output)


if __name__ == "__main__":
    main()

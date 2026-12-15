#!/usr/bin/env bash
# Сборка установщика GameTune (NSIS 3, makensis есть и для Linux, и для Windows).
# Использование: installer/build-installer.sh <версия> <x.x.x.x> <папка сборки> [выходной файл]
# Папка сборки — как artifacts/win-x64-<версия>: GameTune.exe, PresentMon/, notices/.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
ver="$1"; vi="$2"; src="$(cd "$3" && pwd)"
out="${4:-$PWD/GameTune-Setup-$ver.exe}"
python3 "$here/art/make-art.py" "${ver//-/ }" >/dev/null 2>&1 || echo "Картинки не перерисованы (нужен cairocffi) — используются готовые art/*.bmp"
makensis -V2 -DVERSION="$ver" -DVIVERSION="$vi" -DSRC="$src" -DOUTFILE="$out" "$here/GameTune.nsi"
sha256sum "$out"

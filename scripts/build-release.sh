#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DIST_DIR="$ROOT_DIR/dist"
STAGE_DIR="$DIST_DIR/.stage"

rm -rf "$DIST_DIR"
mkdir -p "$STAGE_DIR/linux/hollow-knight-live-map" "$STAGE_DIR/win/hollow-knight-live-map"

# --- Linux Portable Package ---
L="$STAGE_DIR/linux/hollow-knight-live-map"
mkdir -p "$L/app" "$L/assets" "$L/prebuilt/plugins" "$L/scripts/linux"
cp -r "$ROOT_DIR/app/static" "$L/app/"
cp -f "$ROOT_DIR/app/server.py" "$L/app/"
cp -r "$ROOT_DIR/assets/hk1" "$L/assets/"
cp -f "$ROOT_DIR/prebuilt/plugins/"*.dll "$L/prebuilt/plugins/"
cp -f "$ROOT_DIR/scripts/linux/install.sh" "$ROOT_DIR/scripts/linux/start.sh" "$L/scripts/linux/"
cp -f "$ROOT_DIR/requirements.txt" "$ROOT_DIR/README.md" "$ROOT_DIR/LICENSE" "$L/"
chmod +x "$L/scripts/linux/"*.sh "$L/app/server.py"

tar -C "$STAGE_DIR/linux" -czf "$DIST_DIR/HKLiveMap-Linux-x64.tar.gz" hollow-knight-live-map

# --- Windows Portable Package ---
W="$STAGE_DIR/win/hollow-knight-live-map"
mkdir -p "$W/app" "$W/assets" "$W/prebuilt/plugins"
cp -r "$ROOT_DIR/app/static" "$W/app/"
cp -f "$ROOT_DIR/app/server.py" "$W/app/"
cp -r "$ROOT_DIR/assets/hk1" "$W/assets/"
cp -f "$ROOT_DIR/prebuilt/plugins/"*.dll "$W/prebuilt/plugins/"
cp -f "$ROOT_DIR/scripts/windows/install-mods.bat" "$W/install-mods.bat"
cp -f "$ROOT_DIR/scripts/windows/start.bat" "$W/start.bat"
cp -f "$ROOT_DIR/requirements.txt" "$ROOT_DIR/README.md" "$ROOT_DIR/LICENSE" "$W/"

python3 - <<'PY' "$STAGE_DIR/win" "$DIST_DIR/HKLiveMap-Windows-x64-portable.zip"
import pathlib, sys, zipfile
src_root = pathlib.Path(sys.argv[1])
out_zip = pathlib.Path(sys.argv[2])
with zipfile.ZipFile(out_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
    for p in sorted(src_root.rglob("*")):
        if p.is_file():
            zf.write(p, arcname=p.relative_to(src_root))
PY

rm -rf "$STAGE_DIR"
ls -lh "$DIST_DIR"

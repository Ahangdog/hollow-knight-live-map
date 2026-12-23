#!/usr/bin/env python3
"""Hollow Knight 1 & Silksong Live Map Companion Server (Windows & Linux)."""

from __future__ import annotations

import argparse
import base64
import hashlib
import heapq
import json
import math
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
import urllib.request
import webbrowser
import zipfile
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any
from urllib.parse import parse_qs, unquote, urlparse

IS_WINDOWS = os.name == "nt"

UDP_HOST = "127.0.0.1"
UDP_PORT = 41937
HTTP_HOST = "127.0.0.1"
HTTP_PORT = 41938

if getattr(sys, "frozen", False) and hasattr(sys, "_MEIPASS"):
    _BUNDLE_ROOT = Path(getattr(sys, "_MEIPASS"))
    APP_DIR = _BUNDLE_ROOT / "app"
    STATIC_DIR = APP_DIR / "static"
    BUNDLED_ASSETS_DIR = _BUNDLE_ROOT / "assets"
    BUNDLED_PLUGINS_DIR = _BUNDLE_ROOT / "prebuilt" / "plugins"
else:
    APP_DIR = Path(__file__).resolve().parent
    STATIC_DIR = APP_DIR / "static"
    BUNDLED_ASSETS_DIR = APP_DIR.parent / "assets"
    BUNDLED_PLUGINS_DIR = APP_DIR.parent / "prebuilt" / "plugins"

if IS_WINDOWS:
    _local_app = os.environ.get("LOCALAPPDATA")
    CACHE_DIR = (Path(_local_app) if _local_app else (Path.home() / "AppData" / "Local")) / "hk-live-map"
else:
    CACHE_DIR = Path(os.environ.get("XDG_CACHE_HOME", str(Path.home() / ".cache"))) / "hk-live-map"
SPRITES_DIR = CACHE_DIR / "sprites"
CACHE_DIR.mkdir(parents=True, exist_ok=True)
SPRITES_DIR.mkdir(parents=True, exist_ok=True)
CONFIG_PATH = CACHE_DIR / "config.json"

# Redirect stdout/stderr to a log file when running windowless (--noconsole) on Windows
if sys.stdout is None or sys.stderr is None:
    try:
        _log_fh = open(CACHE_DIR / "server.log", "a", encoding="utf-8", buffering=1)
        if sys.stdout is None:
            sys.stdout = _log_fh  # type: ignore[assignment]
        if sys.stderr is None:
            sys.stderr = _log_fh  # type: ignore[assignment]
    except OSError:
        pass

BEPINEX_WIN_X64_URL = (
    "https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.2/BepInEx_win_x64_5.4.23.2.zip"
)
REQUIRED_PLUGIN_DLLS = ("HKLiveMapTelemetry.dll", "HKBenchBossRespawn.dll")


def _load_config() -> dict[str, Any]:
    if CONFIG_PATH.is_file():
        try:
            obj = json.loads(CONFIG_PATH.read_text(encoding="utf-8"))
            if isinstance(obj, dict):
                return obj
        except Exception:
            pass
    return {}


def _save_config(cfg: dict[str, Any]) -> None:
    try:
        CONFIG_PATH.write_text(json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8")
    except OSError:
        pass


def _sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def _asset_file(gid: str, filename: str) -> Path:
    """Resolve mutable cache asset first, falling back to bundled pre-rendered assets."""
    cached = CACHE_DIR / filename
    if cached.is_file():
        return cached
    bundled = BUNDLED_ASSETS_DIR / gid / filename
    if bundled.is_file():
        return bundled
    return cached


def _steam_roots() -> list[Path]:
    roots: list[Path] = []
    if IS_WINDOWS:
        try:
            import winreg  # type: ignore

            for hive, subkey, valname in (
                (winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam", "SteamPath"),
                (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Valve\Steam", "InstallPath"),
            ):
                try:
                    with winreg.OpenKey(hive, subkey) as k:
                        val, _ = winreg.QueryValueEx(k, valname)
                        if val:
                            roots.append(Path(str(val)))
                except OSError:
                    pass
        except Exception:
            pass
        roots.extend([
            Path(r"C:\Program Files (x86)\Steam"),
            Path(r"C:\Program Files\Steam"),
        ])
    else:
        roots.extend([
            Path.home() / ".local" / "share" / "Steam",
            Path.home() / ".steam" / "steam",
            Path.home() / ".steam" / "root",
            Path.home() / ".var" / "app" / "com.valvesoftware.Steam" / ".local" / "share" / "Steam",
        ])
    dedup: list[Path] = []
    seen: set[str] = set()
    for r in roots:
        try:
            key = str(r.resolve()).lower()
        except OSError:
            key = str(r).lower()
        if key not in seen and r.is_dir():
            seen.add(key)
            dedup.append(r)
    return dedup


def _steam_libraries() -> list[Path]:
    libs: list[Path] = []
    seen: set[str] = set()

    def _add(p: Path) -> None:
        try:
            key = str(p.resolve()).lower()
        except OSError:
            key = str(p).lower()
        if key not in seen and p.is_dir():
            seen.add(key)
            libs.append(p)

    for root in _steam_roots():
        _add(root)
        vdf = root / "steamapps" / "libraryfolders.vdf"
        if vdf.is_file():
            try:
                txt = vdf.read_text(encoding="utf-8", errors="ignore")
                for m in re.finditer(r'"path"\s*"([^"]+)"', txt):
                    raw_path = m.group(1).replace("\\\\", "\\")
                    _add(Path(raw_path))
            except OSError:
                pass
    return libs


def _find_game_dir(folder_name: str, env_override: str = "") -> Path:
    if env_override:
        ov = os.environ.get(env_override, "").strip()
        if ov:
            return Path(ov)
    if folder_name == "Hollow Knight":
        saved = str(_load_config().get("hk1GameDir") or "").strip()
        if saved and Path(saved).is_dir():
            return Path(saved)
    for lib in _steam_libraries():
        cand = lib / "steamapps" / "common" / folder_name
        if cand.is_dir():
            return cand
    return Path(folder_name)


def ensure_windows_mods_installed(game_dir: Path | None = None, allow_prompt: bool = True) -> bool:
    """Install BepInEx 5 + bundled HKLiveMap plugin DLLs on Windows if missing/outdated.

    Returns True if mods are present and up to date (either newly installed or skipped).
    """
    target_dir = game_dir if game_dir is not None else GAMES["hk1"]["dir"]
    if not (target_dir / "hollow_knight.exe").is_file():
        if allow_prompt and IS_WINDOWS:
            try:
                import tkinter as tk
                from tkinter import filedialog

                root = tk.Tk()
                root.withdraw()
                root.attributes("-topmost", True)
                picked = filedialog.askdirectory(title="请选择 Hollow Knight 游戏安装目录（含 hollow_knight.exe）")
                root.destroy()
                if picked and (Path(picked) / "hollow_knight.exe").is_file():
                    target_dir = Path(picked)
                    cfg = _load_config()
                    cfg["hk1GameDir"] = str(target_dir)
                    _save_config(cfg)
                    if game_dir is None:
                        GAMES["hk1"]["dir"] = target_dir
            except Exception as exc:
                print(f"[AutoInstall] Folder picker unavailable: {exc}", flush=True)
        if not (target_dir / "hollow_knight.exe").is_file():
            print(f"[AutoInstall] Hollow Knight directory not found: {target_dir}", flush=True)
            return False

    bep_ok = (target_dir / "winhttp.dll").is_file() and (target_dir / "BepInEx" / "core" / "BepInEx.dll").is_file()
    plug_dir = target_dir / "BepInEx" / "plugins"
    dlls_to_copy: list[tuple[Path, Path]] = []
    if BUNDLED_PLUGINS_DIR.is_dir():
        for name in REQUIRED_PLUGIN_DLLS:
            src = BUNDLED_PLUGINS_DIR / name
            dst = plug_dir / name
            if src.is_file():
                if (not dst.is_file()) or (_sha256_file(src) != _sha256_file(dst)):
                    dlls_to_copy.append((src, dst))

    if bep_ok and not dlls_to_copy:
        print("[AutoInstall] Mods already installed and up to date; skipping install.", flush=True)
        return True

    if not bep_ok:
        print(f"[AutoInstall] Downloading BepInEx 5 (win_x64) to {target_dir} ...", flush=True)
        tmp_zip = Path(tempfile.mkstemp(suffix=".zip")[1])
        try:
            urllib.request.urlretrieve(BEPINEX_WIN_X64_URL, tmp_zip)
            with zipfile.ZipFile(tmp_zip, "r") as zf:
                zf.extractall(target_dir)
        except Exception as exc:
            print(f"[AutoInstall] Failed to install BepInEx 5: {exc}", flush=True)
            return False
        finally:
            try:
                tmp_zip.unlink(missing_ok=True)
            except OSError:
                pass

    if dlls_to_copy:
        plug_dir.mkdir(parents=True, exist_ok=True)
        for src, dst in dlls_to_copy:
            shutil.copy2(src, dst)
            print(f"[AutoInstall] Installed plugin: {dst.name}", flush=True)
    return True


def _discover_hk1_save_dirs() -> list[Path]:
    dirs: list[Path] = []
    env_dir = os.environ.get("HK_SAVE_DIR", "").strip()
    if env_dir:
        dirs.append(Path(env_dir))
    if IS_WINDOWS:
        user_profile = Path(os.environ.get("USERPROFILE", str(Path.home())))
        dirs.append(user_profile / "AppData" / "LocalLow" / "Team Cherry" / "Hollow Knight")
    else:
        for lib in _steam_libraries():
            dirs.append(
                lib / "steamapps" / "compatdata" / "367520" / "pfx" / "drive_c" / "users" / "steamuser"
                / "AppData" / "LocalLow" / "Team Cherry" / "Hollow Knight"
            )
        dirs.append(Path.home() / ".config" / "unity3d" / "Team Cherry" / "Hollow Knight")
    out: list[Path] = []
    seen: set[str] = set()
    for d in dirs:
        key = str(d).lower()
        if key not in seen:
            seen.add(key)
            out.append(d)
    return out


# Pure-Python AES-256-ECB decryption (FIPS-197) so Windows needs zero external tools or pip crypto libs.
_AES_SBOX = (
    0x63,0x7c,0x77,0x7b,0xf2,0x6b,0x6f,0xc5,0x30,0x01,0x67,0x2b,0xfe,0xd7,0xab,0x76,
    0xca,0x82,0xc9,0x7d,0xfa,0x59,0x47,0xf0,0xad,0xd4,0xa2,0xaf,0x9c,0xa4,0x72,0xc0,
    0xb7,0xfd,0x93,0x26,0x36,0x3f,0xf7,0xcc,0x34,0xa5,0xe5,0xf1,0x71,0xd8,0x31,0x15,
    0x04,0xc7,0x23,0xc3,0x18,0x96,0x05,0x9a,0x07,0x12,0x80,0xe2,0xeb,0x27,0xb2,0x75,
    0x09,0x83,0x2c,0x1a,0x1b,0x6e,0x5a,0xa0,0x52,0x3b,0xd6,0xb3,0x29,0xe3,0x2f,0x84,
    0x53,0xd1,0x00,0xed,0x20,0xfc,0xb1,0x5b,0x6a,0xcb,0xbe,0x39,0x4a,0x4c,0x58,0xcf,
    0xd0,0xef,0xaa,0xfb,0x43,0x4d,0x33,0x85,0x45,0xf9,0x02,0x7f,0x50,0x3c,0x9f,0xa8,
    0x51,0xa3,0x40,0x8f,0x92,0x9d,0x38,0xf5,0xbc,0xb6,0xda,0x21,0x10,0xff,0xf3,0xd2,
    0xcd,0x0c,0x13,0xec,0x5f,0x97,0x44,0x17,0xc4,0xa7,0x7e,0x3d,0x64,0x5d,0x19,0x73,
    0x60,0x81,0x4f,0xdc,0x22,0x2a,0x90,0x88,0x46,0xee,0xb8,0x14,0xde,0x5e,0x0b,0xdb,
    0xe0,0x32,0x3a,0x0a,0x49,0x06,0x24,0x5c,0xc2,0xd3,0xac,0x62,0x91,0x95,0xe4,0x79,
    0xe7,0xc8,0x37,0x6d,0x8d,0xd5,0x4e,0xa9,0x6c,0x56,0xf4,0xea,0x65,0x7a,0xae,0x08,
    0xba,0x78,0x25,0x2e,0x1c,0xa6,0xb4,0xc6,0xe8,0xdd,0x74,0x1f,0x4b,0xbd,0x8b,0x8a,
    0x70,0x3e,0xb5,0x66,0x48,0x03,0xf6,0x0e,0x61,0x35,0x57,0xb9,0x86,0xc1,0x1d,0x9e,
    0xe1,0xf8,0x98,0x11,0x69,0xd9,0x8e,0x94,0x9b,0x1e,0x87,0xe9,0xce,0x55,0x28,0xdf,
    0x8c,0xa1,0x89,0x0d,0xbf,0xe6,0x42,0x68,0x41,0x99,0x2d,0x0f,0xb0,0x54,0xbb,0x16,
)
_AES_INV_SBOX = [0] * 256
for _i, _v in enumerate(_AES_SBOX):
    _AES_INV_SBOX[_v] = _i
_AES_INV_SBOX = tuple(_AES_INV_SBOX)
_AES_RCON = (0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40)


def _gmul(a: int, b: int) -> int:
    p = 0
    for _ in range(8):
        if b & 1:
            p ^= a
        hi = a & 0x80
        a = (a << 1) & 0xFF
        if hi:
            a ^= 0x1B
        b >>= 1
    return p


_GM9 = tuple(_gmul(x, 9) for x in range(256))
_GM11 = tuple(_gmul(x, 11) for x in range(256))
_GM13 = tuple(_gmul(x, 13) for x in range(256))
_GM14 = tuple(_gmul(x, 14) for x in range(256))


def _aes256_expand_key(key: bytes) -> list[list[int]]:
    w = [list(key[i : i + 4]) for i in range(0, 32, 4)]
    for i in range(8, 60):
        t = w[i - 1][:]
        if i % 8 == 0:
            t = [_AES_SBOX[t[1]] ^ _AES_RCON[(i // 8) - 1], _AES_SBOX[t[2]], _AES_SBOX[t[3]], _AES_SBOX[t[0]]]
        elif i % 8 == 4:
            t = [_AES_SBOX[b] for b in t]
        p = w[i - 8]
        w.append([p[0] ^ t[0], p[1] ^ t[1], p[2] ^ t[2], p[3] ^ t[3]])
    return [[b for word in w[r * 4 : (r + 1) * 4] for b in word] for r in range(15)]


def _aes256_ecb_decrypt(ciphertext: bytes, key: bytes) -> bytes:
    if len(ciphertext) % 16 != 0:
        raise ValueError("AES ciphertext length must be a multiple of 16")
    rks = _aes256_expand_key(key)
    inv_s = _AES_INV_SBOX
    gm9, gm11, gm13, gm14 = _GM9, _GM11, _GM13, _GM14
    out = bytearray(len(ciphertext))
    rk14 = rks[14]
    rk0 = rks[0]
    for off in range(0, len(ciphertext), 16):
        s = [ciphertext[off + j] ^ rk14[j] for j in range(16)]
        # Round 14 -> InvShiftRows + InvSubBytes
        s = [
            inv_s[s[0]], inv_s[s[13]], inv_s[s[10]], inv_s[s[7]],
            inv_s[s[4]], inv_s[s[1]],  inv_s[s[14]], inv_s[s[11]],
            inv_s[s[8]], inv_s[s[5]],  inv_s[s[2]],  inv_s[s[15]],
            inv_s[s[12]],inv_s[s[9]],  inv_s[s[6]],  inv_s[s[3]],
        ]
        for r in range(13, 0, -1):
            rk = rks[r]
            t0 = s[0] ^ rk[0];   t1 = s[1] ^ rk[1];   t2 = s[2] ^ rk[2];   t3 = s[3] ^ rk[3]
            t4 = s[4] ^ rk[4];   t5 = s[5] ^ rk[5];   t6 = s[6] ^ rk[6];   t7 = s[7] ^ rk[7]
            t8 = s[8] ^ rk[8];   t9 = s[9] ^ rk[9];   t10= s[10]^ rk[10];  t11= s[11]^ rk[11]
            t12= s[12]^ rk[12];  t13= s[13]^ rk[13];  t14= s[14]^ rk[14];  t15= s[15]^ rk[15]
            c0 = gm14[t0] ^ gm11[t1] ^ gm13[t2] ^ gm9[t3]
            c1 = gm9[t0]  ^ gm14[t1] ^ gm11[t2] ^ gm13[t3]
            c2 = gm13[t0] ^ gm9[t1]  ^ gm14[t2] ^ gm11[t3]
            c3 = gm11[t0] ^ gm13[t1] ^ gm9[t2]  ^ gm14[t3]
            c4 = gm14[t4] ^ gm11[t5] ^ gm13[t6] ^ gm9[t7]
            c5 = gm9[t4]  ^ gm14[t5] ^ gm11[t6] ^ gm13[t7]
            c6 = gm13[t4] ^ gm9[t5]  ^ gm14[t6] ^ gm11[t7]
            c7 = gm11[t4] ^ gm13[t5] ^ gm9[t6]  ^ gm14[t7]
            c8 = gm14[t8] ^ gm11[t9] ^ gm13[t10]^ gm9[t11]
            c9 = gm9[t8]  ^ gm14[t9] ^ gm11[t10]^ gm13[t11]
            c10= gm13[t8] ^ gm9[t9]  ^ gm14[t10]^ gm11[t11]
            c11= gm11[t8] ^ gm13[t9] ^ gm9[t10] ^ gm14[t11]
            c12= gm14[t12]^ gm11[t13]^ gm13[t14]^ gm9[t15]
            c13= gm9[t12] ^ gm14[t13]^ gm11[t14]^ gm13[t15]
            c14= gm13[t12]^ gm9[t13] ^ gm14[t14]^ gm11[t15]
            c15= gm11[t12]^ gm13[t13]^ gm9[t14] ^ gm14[t15]
            s = [
                inv_s[c0],  inv_s[c13], inv_s[c10], inv_s[c7],
                inv_s[c4],  inv_s[c1],  inv_s[c14], inv_s[c11],
                inv_s[c8],  inv_s[c5],  inv_s[c2],  inv_s[c15],
                inv_s[c12], inv_s[c9],  inv_s[c6],  inv_s[c3],
            ]
        for j in range(16):
            out[off + j] = s[j] ^ rk0[j]
    return bytes(out)


def safe_sprite_name(name: str) -> str:
    return re.sub(r"[^A-Za-z0-9._-]", "_", name)


HK1_BIOMES: list[dict[str, str]] = [
    {"id": "TOWN",            "cn": "德特茅斯",   "fill": "#c28232", "stroke": "#fde09b"},
    {"id": "CLIFFS",          "cn": "呼啸悬崖",   "fill": "#436b8e", "stroke": "#a6d1f5"},
    {"id": "CROSSROADS",      "cn": "遗忘十字路", "fill": "#2563eb", "stroke": "#8cc8ff"},
    {"id": "GREEN_PATH",      "cn": "苍绿之径",   "fill": "#16a34a", "stroke": "#86efac"},
    {"id": "CRYSTAL_PEAK",    "cn": "水晶山峰",   "fill": "#c026d3", "stroke": "#f5c2ff"},
    {"id": "RESTING_GROUNDS", "cn": "安息之地",   "fill": "#ea580c", "stroke": "#fdba74"},
    {"id": "FOG_CANYON",      "cn": "雾之峡谷",   "fill": "#ec4899", "stroke": "#fbcfe8"},
    {"id": "QUEENS_GARDENS",  "cn": "王后花园",   "fill": "#0d9488", "stroke": "#5eead4"},
    {"id": "FUNGAL_WASTES",   "cn": "真菌荒地",   "fill": "#84b816", "stroke": "#d9f99d"},
    {"id": "CITY_OF_TEARS",   "cn": "泪水之城",   "fill": "#5b4cf0", "stroke": "#bcb6ff"},
    {"id": "WATERWAYS",       "cn": "皇家水道",   "fill": "#0891b2", "stroke": "#67e8f9"},
    {"id": "KINGDOMS_EDGE",   "cn": "王国边缘",   "fill": "#a68e6e", "stroke": "#f1e3cc"},
    {"id": "HIVE",            "cn": "蜂巢",       "fill": "#e08e0b", "stroke": "#fde047"},
    {"id": "DEEPNEST",        "cn": "深邃巢穴",   "fill": "#cf1d48", "stroke": "#fda4af"},
    {"id": "ANCIENT_BASIN",   "cn": "古老盆地",   "fill": "#64748b", "stroke": "#e2e8f0"},
    {"id": "ABYSS",           "cn": "深渊",       "fill": "#7e22ce", "stroke": "#d8b4fe"},
]
HK1_BIOME_BY_ID: dict[str, dict[str, str]] = {b["id"]: b for b in HK1_BIOMES}


def _hex_to_rgb(h: str) -> tuple[int, int, int]:
    s = (h or "").lstrip("#")
    if len(s) == 6:
        try:
            return int(s[0:2], 16), int(s[2:4], 16), int(s[4:6], 16)
        except ValueError:
            pass
    return (180, 200, 230)


def classify_hk1_room_biome(room: dict[str, Any]) -> str:
    sc_low = str(room.get("scene") or "").strip().lower()
    z = str(room.get("zone") or "").strip().lower()
    orig_col = str(room.get("origColor") or room.get("color") or "").strip().upper()
    if sc_low == "town":
        return "TOWN"
    if sc_low.startswith("tutorial") or "cliffs" in z:
        return "CLIFFS"
    if sc_low.startswith("hive_"):
        return "HIVE"
    if "ancient basin" in z or z == "abyss":
        if sc_low.startswith(("abyss_06", "abyss_08", "abyss_09", "abyss_10", "abyss_12", "abyss_15", "abyss_16")) or orig_col == "#747474":
            return "ABYSS"
        return "ANCIENT_BASIN"
    if "crossroads" in z:
        return "CROSSROADS"
    if "green_path" in z or "greenpath" in z:
        return "GREEN_PATH"
    if "fog_canyon" in z or "fog canyon" in z:
        return "FOG_CANYON"
    if "queens_gardens" in z or "royal_gardens" in z:
        return "QUEENS_GARDENS"
    if "fungal" in z or "wastes" in z:
        return "FUNGAL_WASTES"
    if "crystal" in z or "mines" in z:
        return "CRYSTAL_PEAK"
    if "resting" in z:
        return "RESTING_GROUNDS"
    if "city" in z:
        return "CITY_OF_TEARS"
    if "waterways" in z:
        return "WATERWAYS"
    if "kingdoms_edge" in z or "outskirts" in z:
        return "KINGDOMS_EDGE"
    if "deepnest" in z:
        return "DEEPNEST"
    return "CROSSROADS"


def build_vector_assets(gid: str) -> bool:
    """Convert map_image_<gid>.png into per-biome colored Cave Fill + infinite-zoom potrace Bezier Path2Ds."""
    src = CACHE_DIR / f"map_image_{gid}.png"
    if not src.is_file():
        return False
    try:
        import concurrent.futures
        from PIL import Image, ImageChops, ImageFilter

        im = Image.open(src).convert("RGBA")
        w, h = im.size
        r, g, b, a = im.split()

        meta_p = _asset_file(gid, f"map_image_{gid}.json")
        layout_p = _asset_file(gid, f"layout_{gid}.json")
        meta = json.loads(meta_p.read_text(encoding="utf-8")) if meta_p.is_file() else None
        raw_layout = json.loads(layout_p.read_text(encoding="utf-8")) if layout_p.is_file() else None
        rooms = [rm for rm in ((raw_layout or {}).get("rooms") or []) if not is_junk_room_name(str(rm.get("scene") or ""))]

        mx = ImageChops.lighter(ImageChops.lighter(r, g), b)
        premult = ImageChops.multiply(mx, a)
        local_bg = premult.filter(ImageFilter.BoxBlur(8))
        diff = ImageChops.subtract(premult, local_bg)
        smooth_diff = diff.filter(ImageFilter.GaussianBlur(radius=1.8))
        pgm_im = smooth_diff.point(lambda v: 0 if v >= 13 else 255)
        stroke_bin = smooth_diff.point(lambda v: 255 if v >= 13 else 0)

        def _trace_mask(mask_l: Any) -> str:
            with tempfile.TemporaryDirectory() as td:
                pgm_p = Path(td) / "strokes.pgm"
                svg_p = Path(td) / "strokes.svg"
                mask_l.save(pgm_p)
                subprocess.run(
                    [
                        "potrace", "-s", "--flat",
                        "--turdsize", "8", "--alphamax", "1.1", "--opttolerance", "0.25",
                        "-o", str(svg_p), str(pgm_p),
                    ],
                    check=True,
                    timeout=25,
                )
                svg_txt = svg_p.read_text(encoding="utf-8", errors="ignore")
            m_svg = re.search(r'<path[^>]*\bd="([^"]+)"', svg_txt)
            return re.sub(r"\s+", " ", m_svg.group(1)).strip() if m_svg else ""

        zones_payload: list[dict[str, Any]] = []
        fw = 1536
        fh = max(192, int(round(h * (fw / w))))

        if gid == "hk1" and meta and rooms:
            min_x, max_x = float(meta["minX"]), float(meta["maxX"])
            min_y, max_y = float(meta["minY"]), float(meta["maxY"])
            span_x, span_y = max(1e-6, max_x - min_x), max(1e-6, max_y - min_y)

            biome_idx_by_id = {bm["id"]: idx + 1 for idx, bm in enumerate(HK1_BIOMES)}
            room_boxes: list[tuple[float, float, float, float, int, tuple[int, int, int]]] = []
            for rm in rooms:
                bid = classify_hk1_room_biome(rm)
                b_num = biome_idx_by_id[bid]
                rx, ry = float(rm.get("x") or 0.0), float(rm.get("y") or 0.0)
                hw = max(0.05, float(rm.get("w") or 0.1) * 0.52)
                hh = max(0.05, float(rm.get("h") or 0.1) * 0.52)
                ocol = _hex_to_rgb(str(rm.get("origColor") or rm.get("color") or ""))
                room_boxes.append((rx, ry, hw, hh, b_num, ocol))

            gw = 768
            gh = max(128, int(round(h * (gw / w))))
            small_im = im.resize((gw, gh), Image.Resampling.BILINEAR)
            s_px = small_im.load()

            id_grid = Image.new("L", (gw, gh), 0)
            id_px = id_grid.load()
            col_grid = Image.new("RGB", (gw, gh), (12, 18, 32))
            col_px = col_grid.load()

            fill_rgbs = {idx + 1: _hex_to_rgb(bm["fill"]) for idx, bm in enumerate(HK1_BIOMES)}
            acc_wx = {idx + 1: 0.0 for idx in range(len(HK1_BIOMES))}
            acc_wy = {idx + 1: 0.0 for idx in range(len(HK1_BIOMES))}
            acc_cnt = {idx + 1: 0 for idx in range(len(HK1_BIOMES))}

            row_buckets: list[list[tuple[float, float, float, float, int, tuple[int, int, int]]]] = []
            for gy in range(gh):
                wy = max_y - (gy + 0.5) / gh * span_y
                row_buckets.append([rb for rb in room_boxes if abs(wy - rb[1]) <= rb[3] + 0.35])

            for gy in range(gh):
                wy = max_y - (gy + 0.5) / gh * span_y
                bucket = row_buckets[gy]
                for gx in range(gw):
                    pr, pg, pb, pa = s_px[gx, gy]
                    wx = min_x + (gx + 0.5) / gw * span_x
                    best_b = 0
                    best_score = 1e9
                    for rx, ry, hw, hh, b_num, ocol in bucket:
                        dx = abs(wx - rx)
                        if dx > hw:
                            continue
                        dy = abs(wy - ry)
                        if dy > hh:
                            continue
                        nd = max(dx / hw, dy / hh)
                        if pa > 25:
                            pm = max(1, pr, pg, pb)
                            om = max(1, ocol[0], ocol[1], ocol[2])
                            cdiff = (
                                abs(pr / pm - ocol[0] / om)
                                + abs(pg / pm - ocol[1] / om)
                                + abs(pb / pm - ocol[2] / om)
                            )
                            score = nd * 0.45 + cdiff * 0.85
                        else:
                            score = nd
                        if score < best_score:
                            best_score = score
                            best_b = b_num

                    if best_b == 0 and pa > 16:
                        for rx, ry, hw, hh, b_num, _ in room_boxes:
                            nd = max(abs(wx - rx) / hw, abs(wy - ry) / hh)
                            if nd < best_score:
                                best_score = nd
                                best_b = b_num

                    if best_b > 0:
                        col_px[gx, gy] = fill_rgbs[best_b]
                        if pa > 20:
                            id_px[gx, gy] = best_b
                            acc_wx[best_b] += wx
                            acc_wy[best_b] += wy
                            acc_cnt[best_b] += 1

            blurred_col = col_grid.filter(ImageFilter.MaxFilter(3)).resize((fw, fh), Image.Resampling.BILINEAR).filter(
                ImageFilter.GaussianBlur(radius=4.0)
            )
            im_f = im.resize((fw, fh), Image.Resampling.BILINEAR)
            fr, fg, fb, fa = im_f.split()
            flum = ImageChops.lighter(ImageChops.lighter(fr, fg), fb)
            shade = flum.point(lambda v: min(255, int(round((0.60 + 0.40 * min(1.0, v / 72.0)) * 255))))
            cr, cg, cb = blurred_col.split()
            cr = ImageChops.multiply(cr, shade)
            cg = ImageChops.multiply(cg, shade)
            cb = ImageChops.multiply(cb, shade)
            cave_alpha = fa.point(lambda v: min(255, int(round(v * 0.80)))).filter(ImageFilter.GaussianBlur(radius=1.1))
            fill_im = Image.merge("RGBA", (cr, cg, cb, cave_alpha))
            fill_im.save(CACHE_DIR / f"map_fill_{gid}.png", "PNG", optimize=True)

            def _trace_one_biome(idx_and_bm: tuple[int, dict[str, str]]) -> dict[str, Any] | None:
                idx, bm = idx_and_bm
                b_num = idx + 1
                if acc_cnt[b_num] == 0:
                    return None
                b_small = id_grid.point(lambda v, target=b_num: 255 if v == target else 0)
                b_small = b_small.filter(ImageFilter.MaxFilter(3))
                b_full = b_small.resize((w, h), Image.Resampling.BILINEAR)
                z_stroke = ImageChops.multiply(stroke_bin, b_full)
                z_pgm = z_stroke.point(lambda v: 0 if v >= 96 else 255)
                d_zone = _trace_mask(z_pgm)
                if not d_zone:
                    return None
                cnt = acc_cnt[b_num]
                return {
                    "id": bm["id"],
                    "cn": bm["cn"],
                    "fill": bm["fill"],
                    "stroke": bm["stroke"],
                    "lx": round(acc_wx[b_num] / cnt, 3),
                    "ly": round(acc_wy[b_num] / cnt, 3),
                    "d": d_zone,
                }

            with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
                traced = list(pool.map(_trace_one_biome, enumerate(HK1_BIOMES)))
            zones_payload = [z for z in traced if z is not None]
        else:
            fill_im = im.resize((fw, fh), Image.Resampling.BILINEAR).filter(ImageFilter.GaussianBlur(radius=3.2))
            fill_im.save(CACHE_DIR / f"map_fill_{gid}.png", "PNG", optimize=True)

        d_str = "" if zones_payload else _trace_mask(pgm_im)
        if not d_str and not zones_payload:
            return False

        now_ts = int(time.time() * 1000)
        vec_payload: dict[str, Any] = {
            "w": w,
            "h": h,
            "d": d_str,
            "zones": zones_payload,
            "ts": now_ts,
        }
        (CACHE_DIR / f"map_vector_{gid}.json").write_text(
            json.dumps(vec_payload, ensure_ascii=False), encoding="utf-8"
        )
        if (CACHE_DIR / f"map_image_{gid}.json").is_file() and meta:
            meta["ts"] = now_ts
            (CACHE_DIR / f"map_image_{gid}.json").write_text(json.dumps(meta), encoding="utf-8")
        return True
    except Exception as exc:
        print(f"build_vector_assets({gid}) error: {exc}", flush=True)
        return False

GAMES = {
    "hk1": {
        "id": "hk1",
        "name": "Hollow Knight",
        "cn": "空洞骑士 1",
        "subtitle": "圣巢 · Hallownest",
        "appid": "367520",
        "runtime": "Windows x64" if IS_WINDOWS else "Proton (Windows x64)",
        "dir": _find_game_dir("Hollow Knight", "HK_GAME_DIR"),
        "bepinex_check": "winhttp.dll",
        "launch_opt": "无需设置启动项" if IS_WINDOWS else 'WINEDLLOVERRIDES="winhttp=n,b" %command%',
    },
    "silksong": {
        "id": "silksong",
        "name": "Hollow Knight: Silksong",
        "cn": "空洞骑士：丝之歌 2",
        "subtitle": "纺络 · Pharloom",
        "appid": "1030300",
        "runtime": "Windows x64" if IS_WINDOWS else "Linux 原生 (x64)",
        "dir": _find_game_dir("Hollow Knight Silksong", "SILKSONG_GAME_DIR"),
        "bepinex_check": "winhttp.dll" if IS_WINDOWS else "run_bepinex.sh",
        "launch_opt": "无需设置启动项" if IS_WINDOWS else "./run_bepinex.sh %command%",
    },
}


JUNK_ROOM_SUBSTRS = (
    "pin", "icon", "text", "label", "compass", "backboard", "arrow",
    "vignette", "background", "border", "frame", "glow", "shadow", "mask",
    "cursor", "shade", "fader",
)


def is_junk_room_name(name: str) -> bool:
    low = (name or "").lower()
    return not low or any(k in low for k in JUNK_ROOM_SUBSTRS)


class CorridorFloorRefiner:
    """Uses the exported map's own drawn horizontal floor strokes to eliminate the
    vanilla GameMap 'mid-corridor floating' offset (caused by 6-11m of underground
    tilemap bedrock padding), while preserving jump arcs and tall multi-tier shafts."""

    def __init__(self) -> None:
        self.ready: dict[str, bool] = {}
        self.meta: dict[str, dict[str, float]] = {}
        self.sizes: dict[str, tuple[int, int]] = {}
        self.stroke_imgs: dict[str, Any] = {}
        self.alpha_imgs: dict[str, Any] = {}

    def ensure_loaded(self, gid: str) -> bool:
        if self.ready.get(gid):
            return True
        src = _asset_file(gid, f"map_image_{gid}.png")
        mp = _asset_file(gid, f"map_image_{gid}.json")
        if not src.is_file() or not mp.is_file():
            return False
        try:
            from PIL import Image, ImageChops, ImageFilter

            meta = json.loads(mp.read_text(encoding="utf-8"))
            im = Image.open(src).convert("RGBA")
            w, h = im.size
            r, g, b, a = im.split()
            mx = ImageChops.lighter(ImageChops.lighter(r, g), b)
            premult = ImageChops.multiply(mx, a)
            diff = ImageChops.subtract(premult, premult.filter(ImageFilter.BoxBlur(8)))
            stroke = diff.point(lambda v: 255 if v >= 15 else 0)
            self.meta[gid] = meta
            self.sizes[gid] = (w, h)
            self.stroke_imgs[gid] = stroke
            self.alpha_imgs[gid] = a
            self.ready[gid] = True
            return True
        except Exception:
            return False

    def invalidate(self, gid: str) -> None:
        self.ready.pop(gid, None)

    def refine(self, gid: str, scene: str, wx: float, wy: float) -> tuple[float, float]:
        if not self.ensure_loaded(gid):
            return wx, wy
        meta = self.meta[gid]
        w, h = self.sizes[gid]
        min_x, max_x = float(meta["minX"]), float(meta["maxX"])
        min_y, max_y = float(meta["minY"]), float(meta["maxY"])
        span_x, span_y = max_x - min_x, max_y - min_y
        if span_x <= 0 or span_y <= 0:
            return wx, wy

        px = int(round((wx - min_x) / span_x * w))
        py = int(round((max_y - wy) / span_y * h))
        if not (10 <= px < w - 10 and 10 <= py < h - 45):
            return wx, wy

        sm_px = self.stroke_imgs[gid].load()
        a_px = self.alpha_imgs[gid].load()
        is_town = scene == "Town"
        max_scan = int(round(0.25 / span_y * h))
        floor_py = None
        for dy in range(1, max_scan + 1):
            yy = py + dy
            if sm_px[px, yy] > 0:
                l_ok = any(sm_px[px - 6, yy + k] > 0 for k in (-2, -1, 0, 1, 2))
                r_ok = any(sm_px[px + 6, yy + k] > 0 for k in (-2, -1, 0, 1, 2))
                below_void = is_town or ((yy + 7 < h) and (a_px[px, yy + 7] < 65))
                if l_ok and r_ok and below_void:
                    floor_py = yy
                    break
        if floor_py is None:
            return wx, wy

        while floor_py > py and sm_px[px, floor_py - 1] > 0:
            floor_py -= 1

        pad = 3.5
        dist = (floor_py - pad) - py
        if dist <= 0:
            return wx, wy
        t = min(1.0, dist / float(max(1, max_scan)))
        weight = 0.80 * (1.0 - 0.55 * t * t)
        new_py = py + dist * weight
        new_wy = max_y - (new_py / h) * span_y
        return wx, round(new_wy, 4)


FLOOR_REFINER = CorridorFloorRefiner()


class HK1ProgressReader:
    """Decrypts the latest Hollow Knight 1 save (user*.dat) to auto-detect collected pins."""

    SAVE_KEY = b"UKu52ePUBwetZ9wNX88o54dnfKRu0T1l"
    SAVE_KEY_HEX = SAVE_KEY.hex()
    SAVE_DIRS = _discover_hk1_save_dirs()

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._pins: list[dict[str, Any]] = []
        self._last_sig: tuple[Any, ...] | None = None
        self._live_by_slot: dict[int, dict[str, Any]] = {}
        self._cached: dict[str, Any] = {
            "saveFile": "",
            "autoCollected": [],
            "visitedScenes": [],
            "autoCount": 0,
        }
        self._load_pins()

    def _load_pins(self) -> None:
        pp = STATIC_DIR / "pins_hk1.json"
        if pp.is_file():
            try:
                self._pins = list(json.loads(pp.read_text(encoding="utf-8")).get("pins") or [])
            except Exception:
                self._pins = []

    def _find_save_for_slot(self, slot: int) -> Path | None:
        if slot not in (1, 2, 3, 4):
            return None
        for d in self.SAVE_DIRS:
            if not d.is_dir():
                continue
            p = d / f"user{slot}.dat"
            if p.is_file():
                return p
        return None

    def _find_latest_save(self) -> Path | None:
        best: Path | None = None
        best_mtime = -1
        for d in self.SAVE_DIRS:
            if not d.is_dir():
                continue
            for n in (1, 2, 3, 4):
                p = d / f"user{n}.dat"
                if p.is_file():
                    try:
                        mt = p.stat().st_mtime_ns
                        if mt > best_mtime:
                            best_mtime = mt
                            best = p
                    except OSError:
                        pass
        return best

    def _decrypt_save(self, path: Path) -> dict[str, Any] | None:
        raw = path.read_bytes()
        if len(raw) < 32:
            return None
        i = 22
        while i < len(raw) and (raw[i] & 0x80):
            i += 1
        i += 1
        if i >= len(raw) - 1:
            return None
        ct = base64.b64decode(raw[i:-1])
        openssl_bin = shutil.which("openssl")
        if openssl_bin:
            try:
                pt = subprocess.check_output(
                    [openssl_bin, "enc", "-d", "-aes-256-ecb", "-K", self.SAVE_KEY_HEX, "-nopad"],
                    input=ct,
                    timeout=3,
                )
            except Exception:
                pt = _aes256_ecb_decrypt(ct, self.SAVE_KEY)
        else:
            pt = _aes256_ecb_decrypt(ct, self.SAVE_KEY)
        pad = pt[-1]
        if 1 <= pad <= 16:
            pt = pt[:-pad]
        return json.loads(pt.decode("utf-8"))

    @staticmethod
    def _normalize_respawn_scene(raw_respawn: str) -> str:
        bench_scene_aliases = {
            "crossroads_shamantemple": "Crossroads_06",
            "room_charm_shop": "Crossroads_04",
            "room_final_boss_atrium": "Crossroads_02",
            "room_shop": "Town",
            "room_mapper": "Town",
            "room_bretta": "Town",
            "room_town_stag_station": "Town",
            "room_nailmaster": "Cliffs_02",
            "room_nailmaster_02": "Fungus1_15",
            "room_nailmaster_03": "Deepnest_East_06",
            "room_mansion": "RestingGrounds_12",
            "room_tram_rg": "RestingGrounds_05",
            "room_tram": "Abyss_03",
            "room_spider_small": "Deepnest_10",
            "deepnest_spider_town": "Deepnest_10",
            "room_colosseum_02": "Deepnest_East_09",
            "room_slug_shrine": "Fungus1_26",
            "fungus3_archive": "Fungus3_47",
            "gg_atrium": "GG_Waterways",
            "grimm_main_tent": "Town",
        }
        return bench_scene_aliases.get(raw_respawn.lower(), raw_respawn)

    def _compute_collected(self, data: dict[str, Any], extra_live_scene: str = "") -> tuple[list[str], list[str]]:
        pd = data.get("playerData") or {}
        sd = data.get("sceneData") or {}

        visited_list = [str(s) for s in (pd.get("scenesVisited") or []) if s]
        if extra_live_scene and extra_live_scene not in visited_list:
            visited_list.append(extra_live_scene)
        visited_low = {s.lower() for s in visited_list}
        grub_scenes = {str(s).lower() for s in (pd.get("scenesGrubRescued") or []) if s}
        root_scenes = {str(s).lower() for s in (pd.get("scenesEncounteredDreamPlantC") or []) if s}
        flame_scenes = {str(s).lower() for s in (pd.get("scenesFlameCollected") or []) if s}

        act_exact: dict[str, set[str]] = {}
        for it in (sd.get("persistentBoolItems") or []):
            if it.get("activated"):
                sc = str(it.get("sceneName") or "").lower()
                oid = str(it.get("id") or "").lower()
                if sc and oid:
                    act_exact.setdefault(sc, set()).add(oid)
        for pair in (data.get("liveActivePbi") or []):
            if isinstance(pair, (list, tuple)) and len(pair) == 2:
                sc, oid = str(pair[0] or "").lower(), str(pair[1] or "").lower()
                if sc and oid:
                    act_exact.setdefault(sc, set()).add(oid)

        zero_rock_ids: dict[str, set[str]] = {}
        for rk in (sd.get("geoRocks") or []):
            if int(rk.get("hitsLeft", 1)) <= 0:
                sc = str(rk.get("sceneName") or "").lower()
                oid = str(rk.get("id") or "").lower()
                if sc and oid:
                    zero_rock_ids.setdefault(sc, set()).add(oid)
        for pair in (data.get("liveZeroRocks") or []):
            if isinstance(pair, (list, tuple)) and len(pair) == 2:
                sc, oid = str(pair[0] or "").lower(), str(pair[1] or "").lower()
                if sc and oid:
                    zero_rock_ids.setdefault(sc, set()).add(oid)
        dupe_rock_mult = {
            ("abyss_06_core", "geo rock abyss"): 2,
            ("crossroads_shamantemple", "geo rock 2"): 2,
        }
        zero_rocks_by_scene: dict[str, int] = {
            sc: sum(dupe_rock_mult.get((sc, oid), 1) for oid in ids)
            for sc, ids in zero_rock_ids.items()
        }

        zero_int_ids: dict[str, set[str]] = {}
        for ii in (sd.get("persistentIntItems") or []):
            if int(ii.get("value", 1)) <= 0:
                sc = str(ii.get("sceneName") or "").lower()
                oid = str(ii.get("id") or "").lower()
                if sc and oid:
                    zero_int_ids.setdefault(sc, set()).add(oid)
        for pair in (data.get("liveZeroInts") or []):
            if isinstance(pair, (list, tuple)) and len(pair) == 2:
                sc, oid = str(pair[0] or "").lower(), str(pair[1] or "").lower()
                if sc and oid:
                    zero_int_ids.setdefault(sc, set()).add(oid)
        zero_ints_by_scene: dict[str, int] = {sc: len(ids) for sc, ids in zero_int_ids.items()}

        def has_pbi(scene_name: str, *exact_ids: str) -> bool:
            oids = act_exact.get(scene_name.lower())
            if not oids:
                return False
            return any(eid.lower() in oids for eid in exact_ids)

        def b(k: str) -> bool:
            return bool(pd.get(k))

        def i(k: str) -> int:
            try:
                return int(pd.get(k) or 0)
            except Exception:
                return 0

        pd_flags: dict[str, bool] = {
            # Abilities, Spells, Nail Arts, Nail & Dream Nail Upgrades (23/23)
            "World_Sense": b("unlockedCompletionRate"),
            "Mothwing_Cloak": b("hasDash"),
            "Mantis_Claw": b("hasWalljump"),
            "Crystal_Heart": b("hasSuperDash"),
            "Monarch_Wings": b("hasDoubleJump"),
            "Shade_Cloak": b("hasShadowDash"),
            "Isma's_Tear": b("hasAcidArmour"),
            "Dream_Nail": b("hasDreamNail"),
            "Vengeful_Spirit": i("fireballLevel") >= 1,
            "Shade_Soul": i("fireballLevel") >= 2,
            "Desolate_Dive": i("quakeLevel") >= 1,
            "Descending_Dark": i("quakeLevel") >= 2,
            "Howling_Wraiths": i("screamLevel") >= 1,
            "Abyss_Shriek": i("screamLevel") >= 2,
            "Cyclone_Slash": b("hasCyclone"),
            "Dash_Slash": b("hasDashSlash"),
            "Great_Slash": b("hasUpwardSlash"),
            "Nail_Upgrade_1": i("nailSmithUpgrades") >= 1,
            "Nail_Upgrade_2": i("nailSmithUpgrades") >= 2,
            "Nail_Upgrade_3": i("nailSmithUpgrades") >= 3,
            "Nail_Upgrade_4": i("nailSmithUpgrades") >= 4,
            "Awoken_Dream_Nail": b("dreamNailUpgraded") or b("dreamReward8"),
            "Seer_Ascension_2400": b("mothDeparted") or b("dreamReward9"),
            # All Charms, White/Void Fragments, Unbreakables & 8 Notches (53/53)
            "Gathering_Swarm": b("gotCharm_1"),
            "Wayward_Compass": b("gotCharm_2"),
            "Grubsong": b("gotCharm_3"),
            "Stalwart_Shell": b("gotCharm_4"),
            "Baldur_Shell": b("gotCharm_5"),
            "Fury_of_the_Fallen": b("gotCharm_6"),
            "Quick_Focus": b("gotCharm_7"),
            "Lifeblood_Heart": b("gotCharm_8"),
            "Lifeblood_Core": b("gotCharm_9"),
            "Defender's_Crest": b("gotCharm_10"),
            "Flukenest": b("gotCharm_11"),
            "Thorns_of_Agony": b("gotCharm_12"),
            "Mark_of_Pride": b("gotCharm_13"),
            "Steady_Body": b("gotCharm_14"),
            "Heavy_Blow": b("gotCharm_15"),
            "Sharp_Shadow": b("gotCharm_16"),
            "Spore_Shroom": b("gotCharm_17"),
            "Longnail": b("gotCharm_18"),
            "Shaman_Stone": b("gotCharm_19"),
            "Soul_Catcher": b("gotCharm_20"),
            "Soul_Eater": b("gotCharm_21"),
            "Glowing_Womb": b("gotCharm_22"),
            "Fragile_Heart": b("gotCharm_23"),
            "Fragile_Greed": b("gotCharm_24"),
            "Fragile_Strength": b("gotCharm_25"),
            "Nailmaster's_Glory": b("gotCharm_26"),
            "Joni's_Blessing": b("gotCharm_27"),
            "Shape_of_Unn": b("gotCharm_28"),
            "Hiveblood": b("gotCharm_29"),
            "Dream_Wielder": b("gotCharm_30"),
            "Dashmaster": b("gotCharm_31"),
            "Quick_Slash": b("gotCharm_32"),
            "Spell_Twister": b("gotCharm_33"),
            "Deep_Focus": b("gotCharm_34"),
            "Grubberfly's_Elegy": b("gotCharm_35"),
            "Sprintmaster": b("gotCharm_37"),
            "Dreamshield": b("gotCharm_38"),
            "Weaversong": b("gotCharm_39"),
            "Grimmchild": b("gotCharm_40"),
            "Queen_Fragment": b("gotQueenFragment") or i("royalCharmState") in (1, 3, 4),
            "King_Fragment": b("gotKingFragment") or i("royalCharmState") in (2, 3, 4),
            "Void_Heart": b("gotShadeCharm") or i("royalCharmState") >= 4,
            "Unbreakable_Heart": b("fragileHealth_unbreakable"),
            "Unbreakable_Greed": b("fragileGreed_unbreakable"),
            "Unbreakable_Strength": b("fragileStrength_unbreakable"),
            "Charm_Notch-Shrumal_Ogres": b("notchShroomOgres"),
            "Charm_Notch-Fog_Canyon": b("notchFogCanyon"),
            "Charm_Notch-Colosseum": b("colosseumBronzeCompleted"),
            "Charm_Notch-Grimm": b("gotGrimmNotch") or b("killedGrimm"),
            "Charm_Notch-Salubra_1": b("salubraNotch1"),
            "Charm_Notch-Salubra_2": b("salubraNotch2"),
            "Charm_Notch-Salubra_3": b("salubraNotch3"),
            "Charm_Notch-Salubra_4": b("salubraNotch4"),
            # Area Maps & Journals
            "Crossroads_Map": b("mapCrossroads"),
            "Greenpath_Map": b("mapGreenpath"),
            "Fog_Canyon_Map": b("mapFogCanyon"),
            "Fungal_Wastes_Map": b("mapFungalWastes"),
            "Ancient_Basin_Map": b("mapAbyss"),
            "Kingdom's_Edge_Map": b("mapOutskirts"),
            "City_of_Tears_Map": b("mapCity"),
            "Royal_Waterways_Map": b("mapWaterways"),
            "Howling_Cliffs_Map": b("mapCliffs"),
            "Crystal_Peak_Map": b("mapMines"),
            "Queen's_Gardens_Map": b("mapRoyalGardens"),
            "Resting_Grounds_Map": b("mapRestingGrounds"),
            "Deepnest_Map-Upper": b("mapDeepnest") or b("corn_deepnestMet1"),
            "Deepnest_Map-Right": b("mapDeepnest") or b("corn_deepnestMet2"),
            "Collector's_Map": b("hasPinGrub") or has_pbi("Ruins2_11", "Shiny Item CollectorMap"),
            "Hunter's_Journal": b("hasJournal"),
            # Shop / Reward Mask Shards, Vessel Fragments, Pale Ores & Keys
            "Mask_Shard-Sly_1": b("slyShellFrag1"),
            "Mask_Shard-Sly_2": b("slyShellFrag2"),
            "Mask_Shard-Sly_3": b("slyShellFrag3"),
            "Mask_Shard-Sly_4": b("slyShellFrag4"),
            "Mask_Shard-Grub_5": has_pbi("Crossroads_38", "Heart Piece") or i("maxHealthBase") >= 9,
            "Mask_Shard-Seer_1500": b("dreamReward7"),
            "Mask_Shard-Grey_Mourner": b("xunRewardGiven") or has_pbi("Room_Mansion", "Heart Piece"),
            "Vessel_Fragment-Sly_1": b("slyVesselFrag1"),
            "Vessel_Fragment-Sly_2": b("slyVesselFrag2"),
            "Vessel_Fragment-Seer_700": b("dreamReward5"),
            "Vessel_Fragment-Stag_Nest": b("vesselFragStagNest"),
            "Pale_Ore-Colosseum": b("colosseumSilverCompleted"),
            "Ore_Seer_300": b("dreamReward4"),
            "Ore_Grub_31": has_pbi("Crossroads_38", "Shiny Item Ore") or i("nailSmithUpgrades") >= 4,
            "Pale_Ore-Basin": has_pbi("Abyss_17", "Shiny Item Stand"),
            "Pale_Ore-Crystal_Peak": has_pbi("Mines_34", "Shiny Item Stand"),
            "Pale_Ore-Nosk": has_pbi("Deepnest_32", "Shiny Item Stand"),
            "Lumafly_Lantern": b("hasLantern"),
            "Simple_Key-Sly": b("slySimpleKey"),
            "Simple_Key-Basin": has_pbi("Abyss_20", "Shiny Item Stand"),
            "Simple_Key-City": has_pbi("Ruins1_17", "Shiny Item"),
            "Simple_Key-Lurker": b("gotLurkerKey"),
            "Elegant_Key": b("hasWhiteKey") or b("usedWhiteKey"),
            "City_Crest": b("hasCityKey") or b("openedCityGate") or has_pbi("Crossroads_10", "Shiny Item"),
            "Tram_Pass": b("hasTramPass") or has_pbi("Deepnest_26b", "Shiny Item"),
            "Shopkeeper's_Key": b("hasSlykey") or b("gaveSlykey") or has_pbi("Mines_11", "Shiny Item Stand"),
            "Love_Key": b("hasLoveKey") or b("openedLoveDoor") or has_pbi("Fungus3_39", "Shiny Item Stand"),
            "King's_Brand": b("hasKingsBrand") or has_pbi("Room_Wyrm", "Shiny Item Stand"),
            "Godtuner": b("hasGodfinder") or has_pbi("GG_Waterways", "Shiny Item Godfinder"),
            "Grimm_Nightmare_Lantern": b("nightmareLanternLit"),
            # Stag Stations, Elevator & Trams (16/16)
            "Dirtmouth_Stag": b("openedTown"),
            "Crossroads_Stag": b("openedCrossroads"),
            "Greenpath_Stag": b("openedGreenpath"),
            "Queen's_Station_Stag": b("openedFungalWastes"),
            "Queen's_Gardens_Stag": b("openedRoyalGardens") or b("openedGardensStagStation"),
            "City_Storerooms_Stag": b("openedRuins1"),
            "King's_Station_Stag": b("openedRuins2"),
            "Resting_Grounds_Stag": b("openedRestingGrounds"),
            "Distant_Village_Stag": b("openedDeepnest"),
            "Hidden_Station_Stag": b("openedHiddenStation"),
            "Stag_Nest_Stag": b("openedStagNest"),
            "Elevator_Pass": b("cityLift1") or b("cityLift2"),
            "Tram_Upper_Crossroads": b("tramOpenedCrossroads") or b("openedTramRestingGrounds"),
            "Tram_Upper_Resting": b("openedTramRestingGrounds"),
            "Tram_Lower_Basin": b("openedTramLower"),
            "Tram_Lower_Edge": b("openedTramLower") or b("tramOpenedDeepnest"),
            # All 51 Bosses & Dreamers (verified against HK 1.5 PlayerData & Battle Scene PBIs)
            "Lurien": b("lurienDefeated"),
            "Monomon": b("monomonDefeated"),
            "Herrah": b("hegemolDefeated"),
            "Boss_Essence-Elder_Hu": b("elderHuDefeated") or b("killedGhostHu"),
            "Boss_Essence-Xero": b("xeroDefeated") or b("killedGhostXero"),
            "Boss_Essence-Gorb": b("aladarSlugDefeated") or b("killedGhostAladar"),
            "Boss_Essence-Marmu": b("mumCaterpillarDefeated") or b("killedGhostMarmu"),
            "Boss_Essence-No_Eyes": b("noEyesDefeated") or b("killedGhostNoEyes"),
            "Boss_Essence-Galien": b("galienDefeated") or b("killedGhostGalien"),
            "Boss_Essence-Markoth": b("markothDefeated") or b("killedGhostMarkoth"),
            "Boss_Essence-Failed_Champion": b("falseKnightDreamDefeated"),
            "Boss_Essence-Soul_Tyrant": b("mageLordDreamDefeated"),
            "Boss_Essence-Lost_Kin": b("infectedKnightDreamDefeated"),
            "Boss_Essence-White_Defender": b("whiteDefenderDefeated"),
            "Boss_Essence-Grey_Prince_Zote": b("greyPrinceDefeated"),
            "Boss_Geo-Massive_Moss_Charger": b("megaMossChargerDefeated") or b("killedMegaMossCharger"),
            "Boss_Geo-Gorgeous_Husk": b("killedGorgeousHusk"),
            "Boss_Geo-Crystal_Guardian": b("defeatedMegaBeamMiner") or b("killedMegaBeamMiner"),
            "Boss_Geo-Enraged_Guardian": b("defeatedMegaBeamMiner2"),
            "Boss_Geo-Gruz_Mother": b("giantFlyDefeated") or b("killedBigFly"),
            "Boss_Geo-Vengefly_King": b("giantBuzzerDefeated") or b("killedBigBuzzer"),
            "Boss_Geo-Sanctum_Soul_Warrior": has_pbi("Ruins1_23", "Battle Scene v2") or (b("killedMageKnight") and b("gotCharm_33")),
            "Boss_Geo-Elegant_Soul_Warrior": has_pbi("Ruins1_31b", "Battle Scene v2") or i("fireballLevel") >= 2,
            "Boss_False_Knight": b("falseKnightDefeated") or b("killedFalseKnight"),
            "Boss_Brooding_Mawlek": b("mawlekDefeated") or b("killedMawlek"),
            "Boss_Hornet_1": b("hornet1Defeated") or b("killedHornet"),
            "Boss_Mantis_Lords": b("defeatedMantisLords") or b("killedMantisLord"),
            "Boss_Soul_Master": b("mageLordDefeated") or b("killedMageLord"),
            "Boss_Watcher_Knights": b("killedBlackKnight") or has_pbi("Ruins2_03", "Battle Control"),
            "Boss_Dung_Defender": b("defeatedDungDefender") or b("killedDungDefender"),
            "Boss_Flukemarm": b("flukeMotherDefeated") or b("killedFlukeMother"),
            "Boss_Broken_Vessel": b("killedInfectedKnight"),
            "Boss_Nosk": b("killedMimicSpider"),
            "Boss_Collector": b("collectorDefeated") or b("killedJarCollector"),
            "Boss_Hornet_2": b("hornetOutskirtsDefeated"),
            "Boss_Uumuu": b("defeatedMegaJelly") or b("killedMegaJellyfish"),
            "Boss_Traitor_Lord": b("killedTraitorLord"),
            "Boss_Hive_Knight": b("killedHiveKnight"),
            "Boss_Hollow_Knight": b("killedHollowKnight"),
            "Boss_Radiance": b("killedFinalBoss"),
            "Boss_Troupe_Master_Grimm": b("killedGrimm"),
            "Boss_Nightmare_King_Grimm": b("killedNightmareGrimm") or b("defeatedNightmareGrimm") or i("grimmChildLevel") >= 4,
            "Boss_Colosseum_Bronze": b("colosseumBronzeCompleted"),
            "Boss_Colosseum_Silver": b("colosseumSilverCompleted"),
            "Boss_Colosseum": b("colosseumGoldCompleted"),
            "Boss_Pale_Lurker": b("killedPaleLurker") or b("gotLurkerKey"),
            "Boss_Pantheon_1": bool((pd.get("bossDoorStateTier1") or {}).get("completed")),
            "Boss_Pantheon_2": bool((pd.get("bossDoorStateTier2") or {}).get("completed")),
            "Boss_Pantheon_3": bool((pd.get("bossDoorStateTier3") or {}).get("completed")),
            "Boss_Pantheon_4": bool((pd.get("bossDoorStateTier4") or {}).get("completed")),
            "Boss_Pantheon_5": bool((pd.get("bossDoorStateTier5") or {}).get("completed")),
            # NPCs & Rescues (verified against HK 1.5 PlayerData)
            "Sly": b("metSlyShop") or b("openedSlyShop"),
            "Sly_(Key)": b("gaveSlykey"),
            "Iselda": b("metIselda") or b("openedMapperShop"),
            "Salubra": b("metCharmSlug"),
            "Leg_Eater": b("metLegEater"),
            "Grubfather": i("grubRewards") >= 1 or "crossroads_38" in visited_low,
            "NPC_Lemm": b("metRelicDealer") or b("metRelicDealerShop"),
            "NPC_Nailsmith": b("metNailsmith") or i("nailSmithUpgrades") >= 1,
            "Seer": b("metMoth") or b("hasDreamNail"),
            "Egg_Shop": b("jijiMet") or b("jijiDoorUnlocked"),
            "NPC_Millibelle": b("metBanker") or b("bankerAccountPurchased"),
            "NPC_Grey_Mourner": b("metXun") or b("xunRewardGiven"),
            "NPC_Tuk": b("tukMet"),
            "NPC_Mask_Maker": b("maskmakerMet"),
            "NPC_Midwife": b("midwifeMet"),
            "NPC_Bardoon": b("bigCatMeet"),
            "NPC_Zote_Deepnest": b("zoteRescuedDeepnest"),
            "NPC_Bretta_Rescue": b("brettaRescued"),
            "Hunter": b("metHunter") or b("hasJournal"),
            # Special Hunter's Journal Entries (5/5)
            "Journal_Entry-Void_Tendrils": b("killedAbyssTendril"),
            "Journal_Entry-Charged_Lumafly": b("killedZapBug"),
            "Journal_Entry-Goam": b("killedWorm"),
            "Journal_Entry-Garpede": b("killedBigCentipede") or has_pbi("Deepnest_44", "Shiny Item Stand"),
            "Journal_Entry-Seal_of_Binding": b("killedBindingSeal"),
        }

        # Exact PBI disambiguation for every multi-item scene (verified from Unity level0..level500)
        exact_pbi_pins: dict[str, tuple[str, tuple[str, ...]]] = {
            "Grub-Collector_1": ("Ruins2_11", ("Grub Bottle",)),
            "Grub-Collector_2": ("Ruins2_11", ("Grub Bottle 2",)),
            "Grub-Collector_3": ("Ruins2_11", ("Grub Bottle 3",)),
            "Grub-Deepnest_Mimic": ("Deepnest_36", ("Grub Bottle",)),
            "Grub-Crystal_Peak_Mimic": ("Mines_16", ("Grub Bottle",)),
            "Grub-City_of_Tears_Left": ("Ruins1_05", ("Grub Bottle (1)", "Grub Bottle")),
            "Mimic_Grub-Deepnest_1": ("Deepnest_36", ("Grub Mimic 1", "Grub Mimic Bottle")),
            "Mimic_Grub-Deepnest_2": ("Deepnest_36", ("Grub Mimic 2", "Grub Mimic Bottle (1)")),
            "Mimic_Grub-Deepnest_3": ("Deepnest_36", ("Grub Mimic 3", "Grub Mimic Bottle (2)")),
            "Mimic_Grub-Crystal_Peak": ("Mines_16", ("Grub Mimic", "Grub Mimic Bottle")),
            "Wanderer's_Journal-Resting_Grounds_Catacombs": ("RestingGrounds_10", ("Shiny Item",)),
            "Hallownest_Seal-Resting_Grounds_Catacombs": ("RestingGrounds_10", ("Shiny Item (1)",)),
            "Rancid_Egg-Weaver's_Den": ("Deepnest_45_v02", ("Shiny Item",)),
            "Rancid_Egg-City_of_Tears_Pleasure_House": ("Ruins_Elevator", ("Shiny Item",)),
            "Wanderer's_Journal-Pleasure_House": ("Ruins_Elevator", ("Shiny Item (1)",)),
            "Wanderer's_Journal-Kingdom's_Edge_Entrance": ("Deepnest_East_07", ("Shiny Item",)),
            "Rancid_Egg-Upper_Kingdom's_Edge": ("Deepnest_East_07", ("Shiny Item (1)",)),
            "King's_Idol-Cliffs": ("Cliffs_01", ("Shiny Item",)),
            "Wanderer's_Journal-Cliffs": ("Cliffs_01", ("Shiny Item (1)",)),
            "King's_Idol-Crystal_Peak": ("Mines_30", ("Shiny Item Stand",)),
            "King's_Idol-Pale_Lurker": ("GG_Lurker", ("Shiny Item",)),
            "Arcane_Egg-Lifeblood_Core": ("Abyss_08", ("Shiny Item (1)",)),
            "Wanderer's_Journal-Crystal_Peak_Crawlers": ("Mines_20", ("Shiny Item (1)",)),
            "Rancid_Egg-Crystal_Peak_Tall_Room": ("Mines_20", ("Egg Sac",)),
            "Hallownest_Seal-Beast's_Den": ("Deepnest_Spider_Town", ("Shiny Item",)),
            "Rancid_Egg-Beast's_Den": ("Deepnest_Spider_Town", ("Egg Sac",)),
            "Hallownest_Seal-Mantis_Lords": ("Fungus2_31", ("Shiny Item",)),
            "Geo_Chest-Mantis_Lords": ("Fungus2_31", ("Mantis Chest",)),
            "Geo_Chest-Junk_Pit_1": ("GG_Waterways", ("Chest",)),
            "Geo_Chest-Junk_Pit_2": ("GG_Waterways", ("Chest (1)",)),
            "Geo_Chest-Junk_Pit_3": ("GG_Waterways", ("Chest (2)",)),
            "Lumafly_Escape-Junk_Pit_Chest_4": ("GG_Waterways", ("Chest (3)",)),
            "Geo_Chest-Junk_Pit_5": ("GG_Waterways", ("Chest (4)",)),
        }

        r12_flames = {
            "Grimmkin_Flame-City_Storerooms", "Grimmkin_Flame-Greenpath", "Grimmkin_Flame-Crystal_Peak",
            "Grimmkin_Flame-King's_Pass", "Grimmkin_Flame-Resting_Grounds", "Grimmkin_Flame-Kingdom's_Edge",
        }

        collected: set[str] = set()
        rock_quota = dict(zero_rocks_by_scene)
        totem_quota = dict(zero_ints_by_scene)

        for p in self._pins:
            pid = str(p.get("id") or "")
            cat = str(p.get("cat") or "")
            sc = str(p.get("scene") or "")
            rsc = str(p.get("rawScene") or sc)
            if not pid:
                continue

            if pd_flags.get(pid):
                collected.add(pid)
                continue

            if pid in exact_pbi_pins:
                esc, eids = exact_pbi_pins[pid]
                if has_pbi(esc, *eids):
                    collected.add(pid)
                continue

            if cat == "grub":
                if rsc.lower() in grub_scenes or has_pbi(rsc, "Grub Bottle"):
                    collected.add(pid)
            elif cat == "root":
                if pid == "Grimmkin_Flame-Brumm":
                    if b("gotBrummsFlame") or b("brummBrokeBrazier") or b("killedNightmareGrimm") or b("defeatedNightmareGrimm") or i("grimmChildLevel") >= 4:
                        collected.add(pid)
                elif pid.startswith("Grimmkin_Flame-"):
                    if rsc.lower() in flame_scenes or has_pbi(rsc, "Flamebearer Spawn"):
                        collected.add(pid)
                    elif pid in r12_flames and (b("killedGrimm") or i("grimmChildLevel") >= 3):
                        collected.add(pid)
                    elif pid not in r12_flames and (b("killedNightmareGrimm") or b("defeatedNightmareGrimm") or i("grimmChildLevel") >= 4):
                        collected.add(pid)
                elif rsc.lower() in root_scenes or sc.lower() in root_scenes or has_pbi(rsc, "Dream Plant"):
                    collected.add(pid)
            elif cat == "mask":
                if has_pbi(rsc, "Heart Piece") or has_pbi(sc, "Heart Piece"):
                    collected.add(pid)
            elif cat == "vessel":
                if has_pbi(rsc, "Vessel Fragment") or has_pbi(sc, "Vessel Fragment"):
                    collected.add(pid)
            elif cat == "relic":
                if pid.startswith("Geo_Chest-"):
                    if has_pbi(rsc, "Chest", "Mantis Chest"):
                        collected.add(pid)
                elif pid.startswith("Lifeblood_Cocoon-"):
                    if has_pbi(rsc, "Health Cocoon"):
                        collected.add(pid)
                elif pid.startswith("Rancid_Egg-"):
                    if has_pbi(rsc, "Egg Sac", "Shiny Item", "Shiny Item (1)", "Shiny Item Stand"):
                        collected.add(pid)
                elif has_pbi(rsc, "Shiny Item", "Shiny Item (1)", "Shiny Item Stand", "Shiny"):
                    collected.add(pid)
            elif cat == "bench":
                if pid == "Bench_Crossroads_Salubra":
                    if "crossroads_04" in visited_low and (b("giantFlyDefeated") or b("killedBigFly")) and ("room_charm_shop" in visited_low or b("metCharmSlug") or b("hasDash")):
                        collected.add(pid)
                elif pid == "Bench_Greenpath_Toll":
                    if has_pbi("Fungus1_31", "Toll Gate Machine"):
                        collected.add(pid)
                elif pid == "Bench_Mantis_Village":
                    if "fungus2_31" in visited_low and (b("defeatedMantisLords") or b("killedMantisLord")):
                        collected.add(pid)
                elif pid == "Bench_City_Toll":
                    if b("tollBenchCity") or has_pbi("Ruins1_31", "Toll Machine Bench"):
                        collected.add(pid)
                elif pid == "Bench_Crystal_Dark":
                    if "mines_18" in visited_low and (b("defeatedMegaBeamMiner") or b("killedMegaBeamMiner")):
                        collected.add(pid)
                elif pid == "Bench_Basin_Toll":
                    if b("tollBenchAbyss") or has_pbi("Abyss_18", "Toll Machine Bench"):
                        collected.add(pid)
                elif pid == "Bench_Hive":
                    if has_pbi("Hive_01", "Hive Bench"):
                        collected.add(pid)
                elif pid == "Bench_QG_Toll":
                    if b("tollBenchQueensGardens") or has_pbi("Fungus3_50", "Toll Machine Bench"):
                        collected.add(pid)
                elif rsc.lower() in visited_low:
                    collected.add(pid)
            elif cat == "geo_soul":
                if pid.startswith("Geo_Rock-"):
                    rem = rock_quota.get(rsc.lower(), 0) or rock_quota.get(sc.lower(), 0)
                    if rem > 0:
                        collected.add(pid)
                        if rock_quota.get(rsc.lower(), 0) > 0:
                            rock_quota[rsc.lower()] -= 1
                        else:
                            rock_quota[sc.lower()] -= 1
                elif pid.startswith("Soul_Totem-"):
                    if has_pbi(rsc, "Ruins Soul Vial") or (pid.startswith("Soul_Totem-Path_of_Pain_") and b("killedBindingSeal")):
                        collected.add(pid)
                    else:
                        rem_t = totem_quota.get(rsc.lower(), 0) or totem_quota.get(sc.lower(), 0)
                        if rem_t > 0:
                            collected.add(pid)
                            if totem_quota.get(rsc.lower(), 0) > 0:
                                totem_quota[rsc.lower()] -= 1
                            else:
                                totem_quota[sc.lower()] -= 1

        return sorted(collected), visited_list

    def update_live_progress(self, payload: dict[str, Any]) -> int:
        if payload.get("game") != "hk1":
            return 0
        pd = payload.get("playerData")
        sd = payload.get("sceneData")
        if not isinstance(pd, dict) or not isinstance(sd, dict):
            return 0
        slot = int(payload.get("profileId") or pd.get("profileID") or 0)
        if slot not in (1, 2, 3, 4):
            slot = 1
        live_sc = str(payload.get("scene") or "")
        auto_col, visited_scenes = self._compute_collected(payload, extra_live_scene=live_sc)
        raw_respawn = str(pd.get("respawnScene") or "")
        respawn_scene = self._normalize_respawn_scene(raw_respawn)
        entry = {
            "ts": time.time(),
            "playTime": float(payload.get("playTime") or pd.get("playTime") or 0.0),
            "slot": slot,
            "respawnScene": respawn_scene,
            "autoCollected": auto_col,
            "visitedScenes": visited_scenes,
            "autoCount": len(auto_col),
        }
        with self._lock:
            self._live_by_slot[slot] = entry
        return len(auto_col)

    def get_progress(
        self,
        gid: str,
        profile_id: int = 0,
        live_visited_count: int | None = None,
        live_scene: str = "",
        slot_gen: int = 0,
        connected: bool = False,
    ) -> dict[str, Any]:
        if gid != "hk1":
            return {"saveFile": "", "saveKey": f"{gid}_default", "slot": 0, "autoCollected": [], "visitedScenes": [], "autoCount": 0}

        if connected and profile_id in (1, 2, 3, 4):
            with self._lock:
                live_entry = self._live_by_slot.get(profile_id)
            if live_entry and (time.time() - float(live_entry["ts"])) < 30.0:
                l_vis = list(live_entry["visitedScenes"])
                if live_scene and live_scene not in l_vis:
                    l_vis.append(live_scene)
                if live_visited_count is None or len(l_vis) <= live_visited_count + 6:
                    return {
                        "saveFile": f"实时内存 · user{profile_id}.dat",
                        "saveKey": f"slot{profile_id}_g{slot_gen}",
                        "slot": profile_id,
                        "respawnScene": live_entry["respawnScene"],
                        "autoCollected": live_entry["autoCollected"],
                        "visitedScenes": l_vis,
                        "autoCount": live_entry["autoCount"],
                        "liveMemory": True,
                    }

        if profile_id in (1, 2, 3, 4):
            save_path = self._find_save_for_slot(profile_id)
            if save_path is None:
                return {
                    "saveFile": f"槽位{profile_id}·新建",
                    "saveKey": f"slot{profile_id}_g{slot_gen}",
                    "slot": profile_id,
                    "autoCollected": [],
                    "visitedScenes": [live_scene] if live_scene else [],
                    "autoCount": 0,
                }
        else:
            save_path = self._find_latest_save()
            if save_path is None:
                with self._lock:
                    self._last_sig = None
                    self._cached = {"saveFile": "", "saveKey": "empty", "slot": 0, "autoCollected": [], "visitedScenes": [], "autoCount": 0}
                return dict(self._cached)

        try:
            st = save_path.stat()
            sig = (str(save_path), st.st_mtime_ns, st.st_size, profile_id, slot_gen)
        except OSError:
            return {"saveFile": "", "saveKey": "empty", "slot": 0, "autoCollected": [], "visitedScenes": [], "autoCount": 0}

        with self._lock:
            if sig == self._last_sig:
                res_copy = dict(self._cached)
                if live_visited_count is not None and len(res_copy.get("visitedScenes") or []) > live_visited_count + 5:
                    return {
                        "saveFile": f"槽位{profile_id}·新建",
                        "saveKey": f"slot{profile_id}_g{slot_gen}",
                        "slot": profile_id,
                        "autoCollected": [],
                        "visitedScenes": [live_scene] if live_scene else [],
                        "autoCount": 0,
                    }
                return res_copy
        try:
            data = self._decrypt_save(save_path)
            if not data:
                return dict(self._cached)
            auto_col, visited_scenes = self._compute_collected(data)
            slot_num = profile_id if profile_id in (1, 2, 3, 4) else int((data.get("playerData") or {}).get("profileID") or 0)
            if live_visited_count is not None and len(visited_scenes) > live_visited_count + 5:
                return {
                    "saveFile": f"槽位{slot_num}·新建",
                    "saveKey": f"slot{slot_num}_g{slot_gen}",
                    "slot": slot_num,
                    "autoCollected": [],
                    "visitedScenes": [live_scene] if live_scene else [],
                    "autoCount": 0,
                }
            raw_respawn = str((data.get("playerData") or {}).get("respawnScene") or "")
            respawn_scene = self._normalize_respawn_scene(raw_respawn)
            res = {
                "saveFile": save_path.name,
                "saveKey": f"slot{slot_num}_g{slot_gen}",
                "slot": slot_num,
                "respawnScene": respawn_scene,
                "autoCollected": auto_col,
                "visitedScenes": visited_scenes,
                "autoCount": len(auto_col),
                "liveMemory": False,
            }
            with self._lock:
                self._last_sig = sig
                self._cached = res
            return dict(res)
        except Exception:
            with self._lock:
                return dict(self._cached)


PROGRESS_READER = HK1ProgressReader()


class LiveMapState:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.selected_game: str = "hk1"
        self.telemetry: dict[str, dict[str, Any]] = {}
        self.last_rx: dict[str, float] = {}
        self.layouts: dict[str, dict[str, Any]] = {}
        self.room_index: dict[str, dict[str, dict[str, Any]]] = {"hk1": {}, "silksong": {}}
        self.calibrations: dict[str, dict[str, Any]] = {"hk1": {}, "silksong": {}}
        self.trails: dict[str, list[dict[str, Any]]] = {"hk1": [], "silksong": []}
        self.visited_nodes: dict[str, dict[str, dict[str, Any]]] = {"hk1": {}, "silksong": {}}
        self.edges: dict[str, list[list[str]]] = {"hk1": [], "silksong": []}
        self.last_scene: dict[str, str] = {"hk1": "", "silksong": ""}
        self.last_outdoor_pos: dict[str, tuple[float, float] | None] = {"hk1": None, "silksong": None}
        self.active_slot: dict[str, int] = {"hk1": 0, "silksong": 0}
        self.last_visited_count: dict[str, int] = {"hk1": -1, "silksong": -1}
        self.layout_slot: dict[str, int] = {"hk1": 0, "silksong": 0}
        self.slot_gen: dict[str, int] = self._load_slot_gen()
        self.room_details: dict[str, dict[str, Any]] = {}
        self.room_detail_seq: dict[str, int] = {"hk1": 0, "silksong": 0}
        self._load_calibrations()
        self._load_cached_layouts()
        self._load_cached_room_details()
        self._load_sessions()

    def _load_slot_gen(self) -> dict[str, int]:
        gp = CACHE_DIR / "slot_gen.json"
        if gp.is_file():
            try:
                raw = json.loads(gp.read_text(encoding="utf-8"))
                if isinstance(raw, dict):
                    return {str(k): int(v) for k, v in raw.items()}
            except Exception:
                pass
        return {}

    def _bump_slot_gen_locked(self, gid: str, slot: int) -> int:
        key = f"{gid}_slot{slot}"
        nxt = int(self.slot_gen.get(key, 0)) + 1
        self.slot_gen[key] = nxt
        try:
            (CACHE_DIR / "slot_gen.json").write_text(json.dumps(self.slot_gen), encoding="utf-8")
        except Exception:
            pass
        return nxt

    def _load_calibrations(self) -> None:
        for gid in GAMES:
            cp = STATIC_DIR / f"calibration_{gid}.json"
            if cp.is_file():
                try:
                    self.calibrations[gid] = json.loads(cp.read_text(encoding="utf-8"))
                except Exception:
                    self.calibrations[gid] = {}

    def _normalize_layout(self, gid: str, payload: dict[str, Any]) -> dict[str, Any]:
        cal = self.calibrations.get(gid) or {}
        scale = float(cal.get("lossyScale") or 1.0)
        already_fixed = bool(payload.get("localScaleFixed"))
        raw_rooms = payload.get("rooms") or []
        norm_rooms: list[dict[str, Any]] = []
        idx: dict[str, dict[str, Any]] = {}
        for r in raw_rooms:
            sname = str(r.get("scene") or "")
            if is_junk_room_name(sname):
                continue
            rc = dict(r)
            if not already_fixed and scale > 0 and scale != 1.0:
                rc["w"] = round(float(rc.get("w") or 0.0) / scale, 5)
                rc["h"] = round(float(rc.get("h") or 0.0) / scale, 5)
            if gid == "hk1":
                if "origColor" not in rc and rc.get("color"):
                    rc["origColor"] = rc["color"]
                bid = classify_hk1_room_biome(rc)
                rc["biome"] = bid
                bm = HK1_BIOME_BY_ID.get(bid)
                if bm:
                    rc["biomeCn"] = bm["cn"]
                    rc["color"] = bm["stroke"]
                    rc["fillColor"] = bm["fill"]
            norm_rooms.append(rc)
            idx[sname.lower()] = rc
        out = dict(payload)
        out["rooms"] = norm_rooms
        out["localScaleFixed"] = True
        self.room_index[gid] = idx
        return out

    def _load_cached_layouts(self) -> None:
        for gid in GAMES:
            p = _asset_file(gid, f"layout_{gid}.json")
            if p.is_file():
                try:
                    raw = json.loads(p.read_text(encoding="utf-8"))
                    norm = self._normalize_layout(gid, raw)
                    self.layouts[gid] = norm
                    if not raw.get("localScaleFixed"):
                        (CACHE_DIR / f"layout_{gid}.json").write_text(json.dumps(norm, ensure_ascii=False), encoding="utf-8")
                except Exception:
                    pass

    def _enrich_room_detail_cavern(self, payload: dict[str, Any]) -> dict[str, Any]:
        """Unions all solid terrain & chunked tk2dTileMap colliders, eliminates 32x32 chunk grid seams
        and underground bedrock padding, and extracts a clean 1:1 playable cavern SVG contour."""
        terrain = payload.get("terrain") or []
        if not terrain:
            return payload
        try:
            from collections import deque
            from PIL import Image, ImageDraw

            raw_sw = float(payload.get("sceneW") or 0.0)
            raw_sh = float(payload.get("sceneH") or 0.0)
            if raw_sw > 4.0 and raw_sh > 4.0:
                min_x, min_y = 0.0, 0.0
                max_x, max_y = raw_sw, raw_sh
            else:
                min_x = min(0.0, float(payload.get("minX") or 0.0))
                min_y = min(0.0, float(payload.get("minY") or 0.0))
                max_x = max(min_x + 10.0, float(payload.get("maxX") or 40.0))
                max_y = max(min_y + 10.0, float(payload.get("maxY") or 30.0))

            span_x = max_x - min_x
            span_y = max_y - min_y
            scale = 4.0 if max(span_x, span_y) <= 260.0 else (2.5 if max(span_x, span_y) <= 450.0 else 1.5)
            gw = max(16, int(round(span_x * scale)) + 1)
            gh = max(16, int(round(span_y * scale)) + 1)

            def w2g(wx: float, wy: float) -> tuple[int, int]:
                return (
                    int(round((wx - min_x) * scale)),
                    int(round((max_y - wy) * scale)),
                )

            solid_im = Image.new("L", (gw, gh), 0)
            draw = ImageDraw.Draw(solid_im)

            for poly in terrain:
                pts = poly.get("pts") or []
                if len(pts) < 2:
                    continue
                is_edge = bool(poly.get("edge"))
                closed = (not is_edge) or (
                    len(pts) >= 3
                    and abs(float(pts[0][0]) - float(pts[-1][0])) < 0.40
                    and abs(float(pts[0][1]) - float(pts[-1][1])) < 0.40
                )
                gpts = [w2g(float(p[0]), float(p[1])) for p in pts]
                if closed and len(gpts) >= 3:
                    draw.polygon(gpts, fill=255)
                else:
                    draw.line(gpts, fill=255, width=max(2, int(round(0.6 * scale))))

            exits = payload.get("exits") or []
            for ex in exits:
                door = str(ex.get("door") or "").lower()
                ex_x = float(ex.get("x") or 0.0)
                ex_y = float(ex.get("y") or 0.0)
                ex_w = max(1.0, float(ex.get("w") or 2.0))
                ex_h = max(1.0, float(ex.get("h") or 2.0))
                if door.startswith("top"):
                    cap_y = ex_y + ex_h * 0.5 + 1.8
                    if cap_y < max_y:
                        p0 = w2g(ex_x - ex_w * 0.85 - 1.5, max_y)
                        p1 = w2g(ex_x + ex_w * 0.85 + 1.5, cap_y)
                        draw.rectangle([min(p0[0], p1[0]), min(p0[1], p1[1]), max(p0[0], p1[0]), max(p0[1], p1[1])], fill=255)
                elif door.startswith("bot"):
                    cap_y = ex_y - ex_h * 0.5 - 1.8
                    if cap_y > min_y:
                        p0 = w2g(ex_x - ex_w * 0.85 - 1.5, cap_y)
                        p1 = w2g(ex_x + ex_w * 0.85 + 1.5, min_y)
                        draw.rectangle([min(p0[0], p1[0]), min(p0[1], p1[1]), max(p0[0], p1[0]), max(p0[1], p1[1])], fill=255)
                elif door.startswith("left"):
                    cap_x = ex_x - ex_w * 0.5 - 1.8
                    if cap_x > min_x:
                        p0 = w2g(min_x, ex_y + ex_h * 0.85 + 1.5)
                        p1 = w2g(cap_x, ex_y - ex_h * 0.85 - 1.5)
                        draw.rectangle([min(p0[0], p1[0]), min(p0[1], p1[1]), max(p0[0], p1[0]), max(p0[1], p1[1])], fill=255)
                elif door.startswith("right"):
                    cap_x = ex_x + ex_w * 0.5 + 1.8
                    if cap_x < max_x:
                        p0 = w2g(cap_x, ex_y + ex_h * 0.85 + 1.5)
                        p1 = w2g(max_x, ex_y - ex_h * 0.85 - 1.5)
                        draw.rectangle([min(p0[0], p1[0]), min(p0[1], p1[1]), max(p0[0], p1[0]), max(p0[1], p1[1])], fill=255)

            seeds_w: list[tuple[float, float]] = []
            max_poi_y = min_y + 12.0
            for ex in exits:
                ex_x, ex_y = float(ex.get("x") or 0.0), float(ex.get("y") or 0.0)
                seeds_w.append((ex_x, ex_y))
                max_poi_y = max(max_poi_y, ex_y)
            for it in (payload.get("items") or []):
                ix, iy = float(it.get("x") or 0.0), float(it.get("y") or 0.0)
                seeds_w.append((ix, iy + 0.8))
                max_poi_y = max(max_poi_y, iy)
            for grp in ("platforms", "hazards", "secrets", "gates"):
                for obj in (payload.get(grp) or []):
                    pts = obj.get("pts") or []
                    if pts:
                        cx = sum(float(p[0]) for p in pts) / len(pts)
                        cy = sum(float(p[1]) for p in pts) / len(pts)
                        seeds_w.append((cx, cy + 0.6))
                        max_poi_y = max(max_poi_y, max(float(p[1]) for p in pts))

            gid = str(payload.get("game") or "hk1")
            sc_name = str(payload.get("scene") or "").lower()
            tel = self.telemetry.get(gid) or {}
            if str(tel.get("scene") or "").lower() == sc_name and tel.get("inGame"):
                tx, ty = float(tel.get("x") or 0.0), float(tel.get("y") or 0.0)
                if min_x <= tx <= max_x and min_y <= ty <= max_y:
                    seeds_w.append((tx, ty + 0.6))
                    max_poi_y = max(max_poi_y, ty)

            if not seeds_w:
                seeds_w.append(((min_x + max_x) * 0.5, (min_y + max_y) * 0.5))

            s_px = solid_im.load()
            open_top = sum(1 for gx in range(gw) if s_px[gx, 0] == 0)
            if open_top > gw * 0.40:
                sky_cap_wy = min(max_y, max_poi_y + 14.0)
                sky_cap_gy = max(0, int(round((max_y - sky_cap_wy) * scale)))
                if sky_cap_gy > 1:
                    draw.rectangle([0, 0, gw - 1, sky_cap_gy], fill=255)
                    s_px = solid_im.load()

            pgm_im = Image.new("L", (gw, gh), 255)
            p_px = pgm_im.load()
            q: deque[tuple[int, int]] = deque()
            max_rad = max(8, int(round(5.5 * scale)))

            for wx, wy in seeds_w:
                gx0, gy0 = w2g(wx, wy)
                found: tuple[int, int] | None = None
                for rad in range(0, max_rad + 1):
                    for dy in range(-rad, rad + 1):
                        xs = (-rad, rad) if abs(dy) < rad else range(-rad, rad + 1)
                        for dx in xs:
                            nx, ny = gx0 + dx, gy0 + dy
                            if 0 <= nx < gw and 0 <= ny < gh and s_px[nx, ny] == 0:
                                found = (nx, ny)
                                break
                        if found:
                            break
                    if found:
                        break
                if found and p_px[found[0], found[1]] == 255:
                    p_px[found[0], found[1]] = 0
                    q.append(found)

            min_gx, min_gy, max_gx, max_gy = gw, gh, 0, 0
            air_cells = 0
            while q:
                x, y = q.popleft()
                air_cells += 1
                if x < min_gx:
                    min_gx = x
                if x > max_gx:
                    max_gx = x
                if y < min_gy:
                    min_gy = y
                if y > max_gy:
                    max_gy = y
                for nx, ny in ((x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1)):
                    if 0 <= nx < gw and 0 <= ny < gh and s_px[nx, ny] == 0 and p_px[nx, ny] == 255:
                        p_px[nx, ny] = 0
                        q.append((nx, ny))

            if air_cells < 12:
                return payload

            pad = 2
            pw, ph = gw + pad * 2, gh + pad * 2
            padded = Image.new("L", (pw, ph), 255)
            padded.paste(pgm_im, (pad, pad))

            if shutil.which("potrace") is None:
                return payload

            with tempfile.TemporaryDirectory() as td:
                pgm_p = Path(td) / "cavern.pgm"
                svg_p = Path(td) / "cavern.svg"
                padded.save(pgm_p)
                subprocess.run(
                    [
                        "potrace", "-s", "--flat",
                        "--turdsize", "4", "--alphamax", "0.55", "--opttolerance", "0.2",
                        "-o", str(svg_p), str(pgm_p),
                    ],
                    check=True,
                    timeout=8,
                )
                svg_txt = svg_p.read_text(encoding="utf-8", errors="ignore")

            m = re.search(r'<path[^>]*\bd="([^"]+)"', svg_txt)
            if not m:
                return payload
            d_str = re.sub(r"\s+", " ", m.group(1)).strip()

            out = dict(payload)
            out["cavern"] = {
                "d": d_str,
                "origX": round(min_x - pad / scale, 4),
                "origY": round(max_y - (ph - pad) / scale, 4),
                "scale": scale,
                "playMinX": round(min_x + min_gx / scale, 2),
                "playMaxX": round(min_x + max_gx / scale, 2),
                "playMinY": round(max_y - max_gy / scale, 2),
                "playMaxY": round(max_y - min_gy / scale, 2),
            }
            return out
        except Exception as exc:
            print(f"_enrich_room_detail_cavern error: {exc}", flush=True)
            return payload

    def _load_cached_room_details(self) -> None:
        for gid in GAMES:
            p = CACHE_DIR / f"room_detail_{gid}.json"
            if p.is_file():
                try:
                    raw = json.loads(p.read_text(encoding="utf-8"))
                    if isinstance(raw, dict) and raw.get("scene"):
                        if not raw.get("cavern"):
                            raw = self._enrich_room_detail_cavern(raw)
                            raw["seq"] = max(1, int(raw.get("seq") or 1)) + 1
                            p.write_text(json.dumps(raw, ensure_ascii=False), encoding="utf-8")
                        self.room_details[gid] = raw
                        self.room_detail_seq[gid] = max(1, int(raw.get("seq") or 1))
                except Exception:
                    pass

    def update_room_detail(self, payload: dict[str, Any]) -> int:
        gid = str(payload.get("game") or "")
        scene = str(payload.get("scene") or "")
        if gid not in GAMES or not scene:
            return 0
        enriched = self._enrich_room_detail_cavern(payload)
        with self.lock:
            seq = int(self.room_detail_seq.get(gid, 0)) + 1
            out = dict(enriched)
            out["seq"] = seq
            self.room_detail_seq[gid] = seq
            self.room_details[gid] = out
        try:
            (CACHE_DIR / f"room_detail_{gid}.json").write_text(
                json.dumps(out, ensure_ascii=False), encoding="utf-8"
            )
        except Exception:
            pass
        return seq

    def get_room_detail(self, gid: str | None = None) -> dict[str, Any]:
        with self.lock:
            target = gid if gid in GAMES else self.selected_game
            rd = self.room_details.get(target)
            if rd:
                return dict(rd)
            return {"ok": False, "game": target, "seq": 0, "scene": ""}

    def _resolve_map_pos_locked(
        self, gid: str, scene: str, x: float, y: float, sw: float, sh: float, pkt: dict[str, Any] | None = None
    ) -> tuple[bool, float, float]:
        if pkt and pkt.get("nativeMapPos") and pkt.get("hasMapPos"):
            mx = float(pkt.get("mapX") or 0.0)
            my = float(pkt.get("mapY") or 0.0)
            mx, my = FLOOR_REFINER.refine(gid, scene, mx, my)
            if self.room_index.get(gid, {}).get(scene.lower()):
                self.last_outdoor_pos[gid] = (mx, my)
            return True, mx, my

        if not scene or scene.startswith("Cinematic_") or y < -500.0:
            prev = self.last_outdoor_pos.get(gid)
            return (True, prev[0], prev[1]) if prev else (False, 0.0, 0.0)

        cal = self.calibrations.get(gid) or {}
        custom = (cal.get("customCompass") or {}).get(scene)
        manual_all = cal.get("manualTilemaps") or {}
        r_idx = self.room_index.get(gid) or {}

        if custom:
            parent_room = r_idx.get(str(custom.get("doorScene") or "").lower())
            if parent_room:
                csw = float(custom.get("sw") or 0.0)
                csh = float(custom.get("sh") or 0.0)
                if csw > 0 and csh > 0:
                    rx = max(0.0, min(1.0, (float(custom["doorX"]) + float(custom.get("ox") or 0.0)) / csw))
                    ry = max(0.0, min(1.0, (float(custom["doorY"]) + float(custom.get("oy") or 0.0)) / csh))
                    mx = float(parent_room["x"]) - float(parent_room["w"]) / 2.0 + rx * float(parent_room["w"])
                    my = float(parent_room["y"]) - float(parent_room["h"]) / 2.0 + ry * float(parent_room["h"])
                    mx, my = FLOOR_REFINER.refine(gid, str(custom.get("doorScene") or ""), mx, my)
                    self.last_outdoor_pos[gid] = (mx, my)
                    return True, round(mx, 4), round(my, 4)

        room = r_idx.get(scene.lower())
        if room:
            mt = manual_all.get(scene)
            if mt:
                ox = float(mt.get("ox") or 0.0)
                oy = float(mt.get("oy") or 0.0)
                ew = float(mt.get("sw") or 0.0)
                eh = float(mt.get("sh") or 0.0)
            else:
                ox, oy = 0.0, 0.0
                nd = self.visited_nodes.get(gid, {}).get(scene)
                ew = float(sw or (nd.get("sceneW") if nd else 0.0) or 0.0)
                eh = float(sh or (nd.get("sceneH") if nd else 0.0) or 0.0)
            if ew > 0 and eh > 0:
                rx = max(0.0, min(1.0, (x + ox) / ew))
                ry = max(0.0, min(1.0, (y + oy) / eh))
                mx = float(room["x"]) - float(room["w"]) / 2.0 + rx * float(room["w"])
                my = float(room["y"]) - float(room["h"]) / 2.0 + ry * float(room["h"])
                mx, my = FLOOR_REFINER.refine(gid, scene, mx, my)
                self.last_outdoor_pos[gid] = (mx, my)
                return True, round(mx, 4), round(my, 4)

        prev = self.last_outdoor_pos.get(gid)
        if prev:
            return True, round(prev[0], 4), round(prev[1], 4)
        return False, 0.0, 0.0

    def _recalibrate_trail_locked(self, gid: str) -> None:
        # First determine settled (sw, sh) per scene from trail + visited_nodes to cure 1-tick transition lag
        settled_dim: dict[str, tuple[float, float]] = {}
        for sc, nd in self.visited_nodes.get(gid, {}).items():
            if (nd.get("sceneW") or 0) > 0 and (nd.get("sceneH") or 0) > 0:
                settled_dim[sc] = (float(nd["sceneW"]), float(nd["sceneH"]))
        for pt in self.trails.get(gid, []):
            sc = str(pt.get("scene") or "")
            if sc and (pt.get("sw") or 0) > 0 and (pt.get("sh") or 0) > 0:
                settled_dim[sc] = (float(pt["sw"]), float(pt["sh"]))

        cleaned: list[dict[str, Any]] = []
        for pt in self.trails.get(gid, []):
            sc = str(pt.get("scene") or "")
            x = float(pt.get("x") or 0.0)
            y = float(pt.get("y") or 0.0)
            if not sc or sc.startswith("Cinematic_") or y < -500.0:
                continue
            sw, sh = settled_dim.get(sc, (float(pt.get("sw") or 0.0), float(pt.get("sh") or 0.0)))
            pt["sw"] = sw
            pt["sh"] = sh
            if pt.get("nativeMapPos") and pt.get("hasMapPos"):
                raw_mx = float(pt.get("rawMapX", pt.get("mapX") or 0.0))
                raw_my = float(pt.get("rawMapY", pt.get("mapY") or 0.0))
                pt["rawMapX"] = raw_mx
                pt["rawMapY"] = raw_my
                rmx, rmy = FLOOR_REFINER.refine(gid, sc, raw_mx, raw_my)
                pt["mapX"] = rmx
                pt["mapY"] = rmy
            else:
                ok, mx, my = self._resolve_map_pos_locked(gid, sc, x, y, sw, sh, None)
                pt["hasMapPos"] = ok
                pt["mapX"] = mx
                pt["mapY"] = my
            cleaned.append(pt)
        self.trails[gid] = cleaned

    def _session_path(self, gid: str, slot: int = 0) -> Path:
        if slot in (1, 2, 3, 4):
            return CACHE_DIR / f"session_{gid}_slot{slot}.json"
        return CACHE_DIR / f"session_{gid}.json"

    def _load_slot_session_locked(self, gid: str, slot: int) -> None:
        self.visited_nodes[gid] = {}
        self.edges[gid] = []
        self.trails[gid] = []
        self.last_scene[gid] = ""
        self.last_outdoor_pos[gid] = None
        sp = self._session_path(gid, slot)
        if not sp.is_file():
            return
        try:
            s = json.loads(sp.read_text(encoding="utf-8"))
            for nd in s.get("visitedNodes") or []:
                sc = str(nd.get("scene") or "")
                if sc:
                    self.visited_nodes[gid][sc] = nd
            self.edges[gid] = list(s.get("edges") or [])
            self.trails[gid] = list(s.get("trail") or [])
            self._recalibrate_trail_locked(gid)
            if s.get("telemetry"):
                t = dict(s["telemetry"])
                sc = str(t.get("scene") or "")
                ok, mx, my = self._resolve_map_pos_locked(
                    gid, sc, float(t.get("x") or 0.0), float(t.get("y") or 0.0),
                    float(t.get("sceneW") or 0.0), float(t.get("sceneH") or 0.0), t
                )
                if ok:
                    t["hasMapPos"] = True
                    t["mapX"] = mx
                    t["mapY"] = my
                self.telemetry[gid] = t
                self.last_scene[gid] = sc
        except Exception:
            pass

    def _load_sessions(self) -> None:
        for gid in GAMES:
            self._load_slot_session_locked(gid, self.active_slot.get(gid, 0))

    def _save_session_locked(self, gid: str) -> None:
        try:
            slot = self.active_slot.get(gid, 0)
            data = {
                "telemetry": self.telemetry.get(gid),
                "trail": self.trails.get(gid, []),
                "visitedNodes": list(self.visited_nodes.get(gid, {}).values()),
                "edges": self.edges.get(gid, []),
            }
            self._session_path(gid, slot).write_text(
                json.dumps(data, ensure_ascii=False), encoding="utf-8"
            )
        except Exception:
            pass

    def update_telemetry(self, pkt: dict[str, Any]) -> None:
        gid = pkt.get("game")
        if gid not in GAMES:
            return
        now = time.time()
        with self.lock:
            scene = str(pkt.get("scene") or "")
            in_game = bool(pkt.get("inGame"))
            x = float(pkt.get("x") or 0.0)
            y = float(pkt.get("y") or 0.0)
            sw = float(pkt.get("sceneW") or 0.0)
            sh = float(pkt.get("sceneH") or 0.0)
            profile_id = int(pkt.get("profileId") or 0)
            visited_cnt = int(pkt.get("visitedCount") or 0)

            if in_game and profile_id in (1, 2, 3, 4):
                prev_slot = self.active_slot.get(gid, 0)
                if prev_slot != profile_id:
                    if prev_slot in (1, 2, 3, 4):
                        self._save_session_locked(gid)
                    self.active_slot[gid] = profile_id
                    self._load_slot_session_locked(gid, profile_id)
                prev_vc = self.last_visited_count.get(gid, -1)
                if (visited_cnt <= 2 and len(self.visited_nodes[gid]) > 3) or (prev_vc > visited_cnt + 3):
                    self.visited_nodes[gid] = {}
                    self.edges[gid] = []
                    self.trails[gid] = []
                    self.last_scene[gid] = ""
                    self.last_outdoor_pos[gid] = None
                    self._bump_slot_gen_locked(gid, profile_id)
                    self._save_session_locked(gid)
                self.last_visited_count[gid] = visited_cnt

            if in_game and scene:
                prev = self.last_scene.get(gid, "")
                # Guard against 1-tick stale sceneW/sceneH carried over from previous scene
                if prev and prev != scene:
                    prev_nd = self.visited_nodes[gid].get(prev)
                    cur_nd = self.visited_nodes[gid].get(scene)
                    if cur_nd and cur_nd.get("sceneW") and cur_nd.get("sceneH"):
                        sw = float(cur_nd["sceneW"])
                        sh = float(cur_nd["sceneH"])
                    elif prev_nd and sw == prev_nd.get("sceneW") and sh == prev_nd.get("sceneH"):
                        # Wait until next tick if dimensions clearly haven't refreshed yet and x/y exceed bounds
                        if x > sw + 2.0 or y > sh + 2.0:
                            sw, sh = 0.0, 0.0

                    edge = [prev, scene]
                    rev = [scene, prev]
                    if edge not in self.edges[gid] and rev not in self.edges[gid]:
                        self.edges[gid].append(edge)
                self.last_scene[gid] = scene

                if scene not in self.visited_nodes[gid]:
                    self.visited_nodes[gid][scene] = {
                        "scene": scene,
                        "zone": pkt.get("zone") or "",
                        "sceneW": sw,
                        "sceneH": sh,
                    }
                else:
                    nd = self.visited_nodes[gid][scene]
                    if pkt.get("zone"):
                        nd["zone"] = pkt["zone"]
                    if sw > 0 and sh > 0:
                        old_w, old_h = float(nd.get("sceneW") or 0.0), float(nd.get("sceneH") or 0.0)
                        nd["sceneW"] = sw
                        nd["sceneH"] = sh
                        if (old_w != sw or old_h != sh):
                            # Backfill any initial ticks of this scene that had stale sw/sh
                            for rpt in reversed(self.trails[gid]):
                                if rpt["scene"] != scene:
                                    break
                                if rpt.get("sw") != sw or rpt.get("sh") != sh:
                                    rpt["sw"] = sw
                                    rpt["sh"] = sh
                                    if not rpt.get("nativeMapPos"):
                                        ok2, mx2, my2 = self._resolve_map_pos_locked(gid, scene, rpt["x"], rpt["y"], sw, sh, None)
                                        rpt["hasMapPos"] = ok2
                                        rpt["mapX"] = mx2
                                        rpt["mapY"] = my2

                raw_native_mx = float(pkt.get("mapX") or 0.0)
                raw_native_my = float(pkt.get("mapY") or 0.0)
                ok_pos, mx, my = self._resolve_map_pos_locked(gid, scene, x, y, sw, sh, pkt)
                pkt = dict(pkt)
                if ok_pos:
                    pkt["hasMapPos"] = True
                    pkt["mapX"] = mx
                    pkt["mapY"] = my

                if not scene.startswith("Cinematic_") and y >= -500.0 and ok_pos:
                    pt = {
                        "scene": scene,
                        "x": x,
                        "y": y,
                        "sw": sw,
                        "sh": sh,
                        "hasMapPos": True,
                        "nativeMapPos": bool(pkt.get("nativeMapPos")),
                        "rawMapX": raw_native_mx,
                        "rawMapY": raw_native_my,
                        "mapX": mx,
                        "mapY": my,
                    }
                    trail = self.trails[gid]
                    if not trail or trail[-1]["scene"] != scene or (
                        abs(trail[-1]["x"] - pt["x"]) > 0.35 or abs(trail[-1]["y"] - pt["y"]) > 0.35
                    ):
                        trail.append(pt)
                        if len(trail) > 600:
                            del trail[: len(trail) - 600]

            self.telemetry[gid] = pkt
            self.last_rx[gid] = now

    def update_layout(self, payload: dict[str, Any]) -> None:
        gid = payload.get("game")
        if gid not in GAMES:
            return
        with self.lock:
            norm = self._normalize_layout(gid, payload)
            self.layouts[gid] = norm
            self.layout_slot[gid] = self.active_slot.get(gid, 0)
            self._recalibrate_trail_locked(gid)
            self._save_session_locked(gid)
        try:
            (CACHE_DIR / f"layout_{gid}.json").write_text(
                json.dumps(norm, ensure_ascii=False), encoding="utf-8"
            )
        except Exception:
            pass

    def clear_trail(self, gid: str) -> None:
        if gid in self.trails:
            with self.lock:
                self.trails[gid].clear()
                self._save_session_locked(gid)

    def snapshot(self, gid: str | None = None) -> dict[str, Any]:
        now = time.time()
        with self.lock:
            target = gid if gid in GAMES else self.selected_game
            t = self.telemetry.get(target)
            rx = self.last_rx.get(target, 0.0)
            connected = (now - rx) < 3.0
            active_games = [g for g in GAMES if (now - self.last_rx.get(g, 0.0)) < 3.0]
            sdir = SPRITES_DIR / target
            sprite_count = sum(1 for _ in sdir.glob("*.png")) if sdir.is_dir() else 0
            meta_p = _asset_file(target, f"map_image_{target}.json")
            map_img_meta = None
            if meta_p.is_file() and _asset_file(target, f"map_image_{target}.png").is_file():
                try:
                    map_img_meta = json.loads(meta_p.read_text(encoding="utf-8"))
                    map_img_meta["hasVector"] = _asset_file(target, f"map_vector_{target}.json").is_file()
                    map_img_meta["hasFill"] = _asset_file(target, f"map_fill_{target}.png").is_file()
                except Exception:
                    map_img_meta = None
            slot = self.active_slot.get(target, 0)
            live_vc = int(t.get("visitedCount")) if (connected and t and t.get("inGame") and t.get("visitedCount") is not None) else None
            live_sc = str(t.get("scene") or "") if (connected and t and t.get("inGame")) else ""
            gen_val = int(self.slot_gen.get(f"{target}_slot{slot}", 0)) if slot > 0 else 0
            prog = PROGRESS_READER.get_progress(target, slot, live_vc, live_sc, gen_val, connected=connected)

            if not connected and not prog.get("saveFile"):
                self.visited_nodes[target] = {}
                self.edges[target] = []
                self.trails[target] = []

            raw_layout = self.layouts.get(target, {"rooms": [], "visited": []})
            active_visited_low = {str(s).lower() for s in (prog.get("visitedScenes") or []) if s}
            for sc in self.visited_nodes.get(target, {}):
                active_visited_low.add(sc.lower())
            if live_sc:
                active_visited_low.add(live_sc.lower())
            if slot > 0 and self.layout_slot.get(target, 0) == slot:
                for sc in (raw_layout.get("visited") or []):
                    active_visited_low.add(str(sc).lower())

            sanitized_rooms = []
            room_by_low: dict[str, dict[str, Any]] = {}
            for r in (raw_layout.get("rooms") or []):
                rc = dict(r)
                sc_low = str(rc.get("scene") or "").lower()
                rc["visited"] = sc_low in active_visited_low
                sanitized_rooms.append(rc)
                if sc_low:
                    room_by_low[sc_low] = rc
            clean_layout = dict(raw_layout)
            clean_layout["rooms"] = sanitized_rooms
            clean_layout["visited"] = sorted(active_visited_low)

            trail_list = list(self.trails.get(target, []))
            last_known_player = None
            if connected and t and t.get("inGame") and str(t.get("scene") or "").lower() in room_by_low:
                sc_name = str(t.get("scene"))
                rm = room_by_low[sc_name.lower()]
                if t.get("hasMapPos"):
                    px, py = float(t.get("mapX") or rm["x"]), float(t.get("mapY") or rm["y"])
                else:
                    sw, sh = float(t.get("sceneW") or 0), float(t.get("sceneH") or 0)
                    rx_ratio = max(0.0, min(1.0, float(t.get("x") or 0) / sw)) if sw > 0 else 0.5
                    ry_ratio = max(0.0, min(1.0, float(t.get("y") or 0) / sh)) if sh > 0 else 0.5
                    px = rm["x"] - rm["w"] / 2 + rx_ratio * rm["w"]
                    py = rm["y"] - rm["h"] / 2 + ry_ratio * rm["h"]
                last_known_player = {"scene": rm["scene"], "x": round(px, 3), "y": round(py, 3), "live": True}
            elif trail_list:
                for pt in reversed(trail_list):
                    psc = str(pt.get("scene") or "").lower()
                    if psc in room_by_low:
                        rm = room_by_low[psc]
                        if pt.get("hasMapPos"):
                            px, py = float(pt.get("mapX") or rm["x"]), float(pt.get("mapY") or rm["y"])
                        else:
                            px = float(rm["x"])
                            py = float(rm["y"] - rm["h"] * 0.24) if psc == "town" else float(rm["y"])
                        last_known_player = {"scene": rm["scene"], "x": round(px, 3), "y": round(py, 3), "live": False}
                        break
            if last_known_player is None:
                rsp = str(prog.get("respawnScene") or "").lower()
                if rsp in room_by_low:
                    rm = room_by_low[rsp]
                    py = float(rm["y"] - rm["h"] * 0.24) if rsp == "town" else float(rm["y"])
                    last_known_player = {"scene": rm["scene"], "x": round(float(rm["x"]), 3), "y": round(py, 3), "live": False}

            return {
                "game": target,
                "connected": connected,
                "activeGames": active_games,
                "telemetry": t,
                "lastKnownPlayer": last_known_player,
                "layout": clean_layout,
                "mapImage": map_img_meta,
                "spriteCount": sprite_count,
                "trail": trail_list,
                "visitedNodes": list(self.visited_nodes.get(target, {}).values()),
                "edges": list(self.edges.get(target, [])),
                "progress": prog,
                "roomDetailSeq": int(self.room_detail_seq.get(target, 0)),
                "roomDetailScene": str((self.room_details.get(target) or {}).get("scene") or ""),
                "serverTime": int(now * 1000),
            }


STATE = LiveMapState()


STAG_STATIONS_HK1 = [
    ("Dirtmouth_Stag", "town", "德特茅斯"),
    ("Crossroads_Stag", "crossroads_47", "遗忘十字路"),
    ("Greenpath_Stag", "fungus1_16_alt", "苍绿之径"),
    ("Queen's_Station_Stag", "fungus2_02", "王后驿站"),
    ("City_Storerooms_Stag", "ruins1_29", "城市仓库"),
    ("King's_Station_Stag", "ruins2_08", "国王驿站"),
    ("Resting_Grounds_Stag", "restinggrounds_09", "安息之地"),
    ("Distant_Village_Stag", "deepnest_09", "遥远村庄"),
    ("Queen's_Gardens_Stag", "fungus3_40", "王后花园"),
    ("Hidden_Station_Stag", "abyss_22", "隐藏的驿站"),
    ("Stag_Nest_Stag", "cliffs_02", "鹿角虫巢穴"),
]


class CorridorNavigator:
    """Two-stage GPS navigator: Ability-aware room doorway planner + C-accelerated 2D corridor centerline A*."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._grids: dict[str, dict[str, Any]] = {}
        self._transitions: dict[str, dict[str, list[str]]] = {}
        self._cache: dict[tuple[Any, ...], dict[str, Any]] = {}

    def _get_transitions(self, gid: str, rooms: dict[str, dict[str, Any]]) -> dict[str, list[str]]:
        tp = STATIC_DIR / f"transitions_{gid}.json"
        if gid not in self._transitions and tp.is_file():
            try:
                self._transitions[gid] = json.loads(tp.read_text(encoding="utf-8"))
            except Exception:
                self._transitions[gid] = {}
        base = self._transitions.get(gid)
        if base:
            return base
        # Fallback geometric touch adjacency for Silksong if transitions file absent
        adj: dict[str, list[str]] = {k: [] for k in rooms}
        items = list(rooms.items())
        pad = 0.14
        for i in range(len(items)):
            ka, a = items[i]
            ax0, ax1 = a["x"] - a["w"] / 2 - pad, a["x"] + a["w"] / 2 + pad
            ay0, ay1 = a["y"] - a["h"] / 2 - pad, a["y"] + a["h"] / 2 + pad
            for j in range(i + 1, len(items)):
                kb, b = items[j]
                if ax0 <= b["x"] + b["w"] / 2 and ax1 >= b["x"] - b["w"] / 2 and ay0 <= b["y"] + b["h"] / 2 and ay1 >= b["y"] - b["h"] / 2:
                    adj[ka].append(kb)
                    adj[kb].append(ka)
        return adj

    def _get_grid(self, gid: str) -> dict[str, Any] | None:
        img_p = _asset_file(gid, f"map_image_{gid}.png")
        meta_p = _asset_file(gid, f"map_image_{gid}.json")
        if not img_p.is_file() or not meta_p.is_file():
            return None
        mtime = img_p.stat().st_mtime_ns
        with self._lock:
            cur = self._grids.get(gid)
            if cur and cur.get("mtime") == mtime:
                return cur
        try:
            from PIL import Image, ImageChops, ImageFilter

            meta = json.loads(meta_p.read_text(encoding="utf-8"))
            im = Image.open(img_p).convert("RGBA")
            gw = 768
            gh = max(128, int(round(im.height * (gw / im.width))))
            small = im.resize((gw, gh), Image.Resampling.BILINEAR)
            im_r, im_g, im_b, im_a = small.split()
            mx = ImageChops.lighter(ImageChops.lighter(im_r, im_g), im_b)
            premult = ImageChops.multiply(mx, im_a)
            local_bg = premult.filter(ImageFilter.BoxBlur(2))
            diff_im = ImageChops.subtract(premult, local_bg)

            walk_im = Image.eval(im_a, lambda a: 255 if a > 28 else 0)
            not_wall = Image.eval(diff_im, lambda d: 255 if d < 15 else 0)
            interior = ImageChops.darker(walk_im, not_wall)
            core1 = interior.filter(ImageFilter.MinFilter(3))
            core2 = core1.filter(ImageFilter.MinFilter(3))
            near_interior = walk_im.filter(ImageFilter.MaxFilter(3))

            b_int = interior.tobytes()
            b_c1 = core1.tobytes()
            b_c2 = core2.tobytes()
            b_walk = walk_im.tobytes()
            b_near = near_interior.tobytes()

            cost = bytearray(gw * gh)
            for idx in range(gw * gh):
                if b_c2[idx]:
                    cost[idx] = 10
                elif b_c1[idx]:
                    cost[idx] = 15
                elif b_int[idx]:
                    cost[idx] = 26
                elif b_walk[idx]:
                    cost[idx] = 95
                elif b_near[idx]:
                    cost[idx] = 180
                else:
                    cost[idx] = 0

            grid_obj = {
                "mtime": mtime,
                "gw": gw,
                "gh": gh,
                "minX": float(meta["minX"]),
                "maxX": float(meta["maxX"]),
                "minY": float(meta["minY"]),
                "maxY": float(meta["maxY"]),
                "cost": cost,
            }
            with self._lock:
                self._grids[gid] = grid_obj
                self._cache.clear()
            return grid_obj
        except Exception:
            return None

    @staticmethod
    def _room_anchor(rm: dict[str, Any]) -> tuple[float, float]:
        sc = str(rm.get("scene") or "").lower()
        y = float(rm["y"] - rm["h"] * 0.24) if sc == "town" else float(rm["y"])
        return float(rm["x"]), y

    def _find_room_path(
        self,
        src: str,
        dst: str,
        rooms: dict[str, dict[str, Any]],
        adj: dict[str, list[str]],
        collected: set[str],
        visited: set[str],
    ) -> tuple[list[str], float]:
        src, dst = src.lower(), dst.lower()
        if src == dst:
            return [src], 0.0
        if src not in rooms or dst not in rooms:
            return [src, dst], 999.0

        has_claw = "Mantis_Claw" in collected
        has_tram = "Tram_Pass" in collected
        has_lift = "Elevator_Pass" in collected
        has_dive = "Desolate_Dive" in collected
        has_lantern = "Lumafly_Lantern" in collected
        has_c_heart = "Crystal_Heart" in collected
        has_shade = "Shade_Cloak" in collected
        has_crest = "City_Crest" in collected or "ruins1_01" in visited

        # Strict boss-locked, key-locked, and ability-locked doorway rules (never route through a locked gate!)
        locked_edges: list[tuple[frozenset[str], bool]] = [
            (frozenset(("crossroads_46", "restinggrounds_05")), has_tram),
            (frozenset(("abyss_03", "abyss_03_b")), has_tram),
            (frozenset(("abyss_03_b", "abyss_03_c")), has_tram),
            (frozenset(("crossroads_49b", "ruins1_28")), has_lift),
            (frozenset(("crossroads_49", "crossroads_49b")), has_lift),
            (frozenset(("tutorial_01", "cliffs_01")), has_claw),
            (frozenset(("fungus2_21", "ruins1_01")), has_crest and not ("ruins1_02" in visited and not has_dive)),
            (frozenset(("fungus2_15", "fungus2_31")), "Boss_Mantis_Lords" in collected),
            (frozenset(("fungus2_15", "fungus2_25")), "Boss_Mantis_Lords" in collected),
            (frozenset(("crossroads_10", "crossroads_06")), "Boss_False_Knight" in collected),
            (frozenset(("ruins1_23", "ruins1_30")), "Boss_Geo-Sanctum_Soul_Warrior" in collected),
            (frozenset(("ruins1_23", "ruins1_25")), "Boss_Geo-Sanctum_Soul_Warrior" in collected),
            (frozenset(("ruins1_31", "ruins1_31b")), "Elegant_Key" in collected),
            (frozenset(("waterways_07", "waterways_13")), "Boss_Dung_Defender" in collected and has_c_heart),
            (frozenset(("waterways_05", "waterways_15")), has_dive and "Lurien" in collected and "Monomon" in collected and "Herrah" in collected),
            (frozenset(("abyss_19", "abyss_21")), "Boss_Broken_Vessel" in collected),
            (frozenset(("abyss_04", "abyss_06_core")), "King's_Brand" in collected),
            (frozenset(("abyss_04", "abyss_05")), "Awoken_Dream_Nail" in collected),
            (frozenset(("deepnest_east_hornet", "deepnest_east_12")), "Boss_Hornet_2" in collected),
            (frozenset(("ruins2_11_b", "ruins2_11")), "Love_Key" in collected),
            (frozenset(("deepnest_37", "deepnest_44")), has_shade),
            (frozenset(("deepnest_east_18", "deepnest_east_10")), has_shade),
            (frozenset(("fungus1_26", "fungus1_slug")), "Isma's_Tear" in collected),
        ]
        blocked_pairs = {pair for (pair, unlocked) in locked_edges if not unlocked}

        pq: list[tuple[float, str]] = [(0.0, src)]
        dist: dict[str, float] = {src: 0.0}
        prev: dict[str, str] = {}

        while pq:
            d, u = heapq.heappop(pq)
            if u == dst:
                out = []
                cur = dst
                while cur in prev:
                    out.append(cur)
                    cur = prev[cur]
                out.append(src)
                return out[::-1], d
            if d > dist.get(u, 1e18):
                continue
            ru = rooms.get(u)
            ux, uy = self._room_anchor(ru) if ru else (0.0, 0.0)
            for v in adj.get(u, ()):
                if v not in rooms:
                    continue
                pair = frozenset((u, v))
                if pair in blocked_pairs and v != dst:
                    continue
                # Even if v == dst, never cross Mantis Lords / False Knight / Broken Vessel / Hornet 2 / Dung Defender / Abyss locked backdoors before unlocking!
                if pair in blocked_pairs and v == dst and pair in {
                    frozenset(("fungus2_15", "fungus2_31")),
                    frozenset(("fungus2_15", "fungus2_25")),
                    frozenset(("crossroads_10", "crossroads_06")),
                    frozenset(("abyss_19", "abyss_21")),
                    frozenset(("deepnest_east_hornet", "deepnest_east_12")),
                    frozenset(("waterways_07", "waterways_13")),
                    frozenset(("abyss_04", "abyss_06_core")),
                }:
                    continue
                rv = rooms[v]
                vx, vy = self._room_anchor(rv)
                step_cost = math.hypot(ux - vx, uy - vy) + 0.22
                # Avoid routing through locked regions as transit shortcuts before player enters them
                if v != dst and not dst.startswith("mines_") and v.startswith("mines_") and v not in visited and not (has_dive and has_lantern):
                    step_cost += 40.0
                if v != dst and not dst.startswith("waterways_") and v.startswith("waterways_") and v not in visited:
                    step_cost += 25.0
                if v not in visited and v != dst:
                    step_cost += 0.35
                nd = d + step_cost
                if nd < dist.get(v, 1e18):
                    dist[v] = nd
                    prev[v] = u
                    heapq.heappush(pq, (nd, v))
        return [src, dst], 999.0

    @staticmethod
    def _simplify_and_smooth(pts: list[tuple[float, float]]) -> list[list[float]]:
        if len(pts) <= 2:
            return [[round(p[0], 3), round(p[1], 3)] for p in pts]

        # Ramer-Douglas-Peucker simplification
        def rdp(seq: list[tuple[float, float]], eps: float) -> list[tuple[float, float]]:
            if len(seq) < 3:
                return seq
            x1, y1 = seq[0]
            x2, y2 = seq[-1]
            dx, dy = x2 - x1, y2 - y1
            denom = math.hypot(dx, dy)
            max_d = -1.0
            idx = 0
            for i in range(1, len(seq) - 1):
                px, py = seq[i]
                if denom < 1e-6:
                    d = math.hypot(px - x1, py - y1)
                else:
                    d = abs(dy * px - dx * py + x2 * y1 - y2 * x1) / denom
                if d > max_d:
                    max_d = d
                    idx = i
            if max_d > eps:
                left = rdp(seq[: idx + 1], eps)
                right = rdp(seq[idx:], eps)
                return left[:-1] + right
            return [seq[0], seq[-1]]

        simp = rdp(pts, 0.036)
        # 1-pass Chaikin corner rounding (preserves corridor interior while eliminating jagged pixel stairs)
        if len(simp) >= 3:
            smooth = [simp[0]]
            for i in range(len(simp) - 1):
                p0, p1 = simp[i], simp[i + 1]
                if i > 0:
                    smooth.append((0.75 * p0[0] + 0.25 * p1[0], 0.75 * p0[1] + 0.25 * p1[1]))
                if i < len(simp) - 2:
                    smooth.append((0.25 * p0[0] + 0.75 * p1[0], 0.25 * p0[1] + 0.75 * p1[1]))
            smooth.append(simp[-1])
            simp = smooth
        return [[round(p[0], 3), round(p[1], 3)] for p in simp]

    def _trace_corridor_walk(
        self,
        grid: dict[str, Any] | None,
        rpath: list[str],
        rooms: dict[str, dict[str, Any]],
        fx: float,
        fy: float,
        tx: float,
        ty: float,
    ) -> list[list[float]]:
        if not grid or not rpath:
            out = [[round(fx, 3), round(fy, 3)]]
            for sc in rpath[1:-1]:
                if sc in rooms:
                    ax, ay = self._room_anchor(rooms[sc])
                    out.append([round(ax, 3), round(ay, 3)])
            out.append([round(tx, 3), round(ty, 3)])
            return out

        gw, gh = grid["gw"], grid["gh"]
        min_x, max_x = grid["minX"], grid["maxX"]
        min_y, max_y = grid["minY"], grid["maxY"]
        cost_grid: bytearray = grid["cost"]

        def w2g(wx: float, wy: float) -> tuple[int, int]:
            gx = int(round((wx - min_x) / (max_x - min_x) * (gw - 1)))
            gy = int(round((max_y - wy) / (max_y - min_y) * (gh - 1)))
            return max(0, min(gw - 1, gx)), max(0, min(gh - 1, gy))

        def g2w(gx: int, gy: int) -> tuple[float, float]:
            wx = min_x + (gx / (gw - 1)) * (max_x - min_x)
            wy = max_y - (gy / (gh - 1)) * (max_y - min_y)
            return wx, wy

        def rbox(r: dict[str, Any], pad: float = 0.16) -> tuple[int, int, int, int]:
            x0, y0 = w2g(r["x"] - r["w"] / 2 - pad, r["y"] + r["h"] / 2 + pad)
            x1, y1 = w2g(r["x"] + r["w"] / 2 + pad, r["y"] - r["h"] / 2 - pad)
            return min(x0, x1), min(y0, y1), max(x0, x1), max(y0, y1)

        def snap(gx: int, gy: int, box: tuple[int, int, int, int] | None) -> tuple[int, int]:
            rx0, ry0, rx1, ry1 = box if box else (0, 0, gw - 1, gh - 1)
            gx = max(rx0, min(rx1, gx))
            gy = max(ry0, min(ry1, gy))
            best = None
            best_sc = 1e9
            for rad in range(0, 34):
                for dy in range(-rad, rad + 1):
                    ny = gy + dy
                    if ny < ry0 or ny > ry1:
                        continue
                    xs = (-rad, rad) if abs(dy) < rad else range(-rad, rad + 1)
                    for dx in xs:
                        nx = gx + dx
                        if nx < rx0 or nx > rx1:
                            continue
                        c = cost_grid[ny * gw + nx]
                        if 0 < c <= 30:
                            sc = rad * 10 + c
                            if sc < best_sc:
                                best_sc = sc
                                best = (nx, ny)
                if best is not None and rad >= 2:
                    return best
            return best or (gx, gy)

        allowed = bytearray(gw * gh)
        for sc in rpath:
            r = rooms.get(sc)
            if not r:
                continue
            x0, y0, x1, y1 = rbox(r, 0.16)
            for yy in range(y0, y1 + 1):
                off = yy * gw
                for xx in range(x0, x1 + 1):
                    allowed[off + xx] = 1

        for i in range(len(rpath) - 1):
            ra, rb = rooms.get(rpath[i]), rooms.get(rpath[i + 1])
            if not ra or not rb:
                continue
            ax0, ay0, ax1, ay1 = rbox(ra, 0.34)
            bx0, by0, bx1, by1 = rbox(rb, 0.34)
            ix0, iy0 = max(ax0, bx0), max(ay0, by0)
            ix1, iy1 = min(ax1, bx1), min(ay1, by1)
            if ix0 <= ix1 and iy0 <= iy1:
                for yy in range(iy0, iy1 + 1):
                    off = yy * gw
                    for xx in range(ix0, ix1 + 1):
                        allowed[off + xx] = 2
            else:
                cxa = max(ax0, min(ax1, (bx0 + bx1) // 2))
                cya = max(ay0, min(ay1, (by0 + by1) // 2))
                cxb = max(bx0, min(bx1, cxa))
                cyb = max(by0, min(by1, cya))
                steps = max(1, int(math.hypot(cxb - cxa, cyb - cya)))
                for s in range(steps + 1):
                    px = int(round(cxa + (cxb - cxa) * s / steps))
                    py = int(round(cya + (cyb - cya) * s / steps))
                    for dy in range(-2, 3):
                        ny = py + dy
                        if 0 <= ny < gh:
                            for dx in range(-2, 3):
                                nx = px + dx
                                if 0 <= nx < gw:
                                    allowed[ny * gw + nx] = 2

        rs, rd = rooms.get(rpath[0]), rooms.get(rpath[-1])
        sx, sy = snap(*w2g(fx, fy), rbox(rs, 0.12) if rs else None)
        ex, ey = snap(*w2g(tx, ty), rbox(rd, 0.12) if rd else None)
        start_idx = sy * gw + sx
        end_idx = ey * gw + ex

        g_score: dict[int, float] = {start_idx: 0.0}
        parent: dict[int, int] = {}
        pq_a: list[tuple[float, float, int, int]] = [(math.hypot(ex - sx, ey - sy) * 10.0, 0.0, sx, sy)]
        nbrs = ((-1, 0, 1.0), (1, 0, 1.0), (0, -1, 1.0), (0, 1, 1.0), (-1, -1, 1.414), (1, -1, 1.414), (-1, 1, 1.414), (1, 1, 1.414))

        found = False
        while pq_a:
            _, g, x, y = heapq.heappop(pq_a)
            u = y * gw + x
            if u == end_idx:
                found = True
                break
            if g > g_score.get(u, 1e18):
                continue
            for dx, dy, mult in nbrs:
                nx, ny = x + dx, y + dy
                if nx < 0 or nx >= gw or ny < 0 or ny >= gh:
                    continue
                v = ny * gw + nx
                al = allowed[v]
                if not al:
                    continue
                c = cost_grid[v]
                if c == 0:
                    c = 240 if al == 2 else 880
                ng = g + c * mult
                if ng < g_score.get(v, 1e18):
                    g_score[v] = ng
                    parent[v] = u
                    heapq.heappush(pq_a, (ng + math.hypot(ex - nx, ey - ny) * 10.0, ng, nx, ny))

        if not found:
            return [[round(fx, 3), round(fy, 3)], [round(tx, 3), round(ty, 3)]]

        raw_pts: list[tuple[float, float]] = [(tx, ty)]
        cur = end_idx
        while cur in parent:
            raw_pts.append(g2w(cur % gw, cur // gw))
            cur = parent[cur]
        raw_pts.append((fx, fy))
        raw_pts.reverse()
        return self._simplify_and_smooth(raw_pts)

    def compute_route(
        self,
        gid: str,
        from_scene: str,
        fx: float | None,
        fy: float | None,
        to_scene: str,
        tx: float | None,
        ty: float | None,
    ) -> dict[str, Any]:
        snap = STATE.snapshot(gid)
        rooms_list = snap.get("layout", {}).get("rooms") or []
        rooms = {str(r.get("scene") or "").lower(): r for r in rooms_list if r.get("scene")}
        src = from_scene.lower().strip()
        dst = to_scene.lower().strip()
        if src not in rooms or dst not in rooms:
            return {"ok": False, "segments": [], "rooms": []}

        rs, rd = rooms[src], rooms[dst]
        sfx, sfy = (fx, fy) if (fx is not None and fy is not None) else self._room_anchor(rs)
        stx, sty = (tx, ty) if (tx is not None and ty is not None) else self._room_anchor(rd)

        prog = snap.get("progress") or {}
        collected = set(prog.get("autoCollected") or [])
        visited = {str(v).lower() for v in (snap.get("layout", {}).get("visited") or [])}
        ability_sig = tuple(sorted(k for k in collected if k.endswith("_Stag") or k in ("Mantis_Claw", "Tram_Pass", "Elevator_Pass", "Desolate_Dive", "Lumafly_Lantern", "City_Crest")))
        cache_key = (gid, src, round(sfx * 12), round(sfy * 12), dst, round(stx * 12), round(sty * 12), ability_sig, len(visited) // 4)
        with self._lock:
            cached = self._cache.get(cache_key)
            if cached:
                return cached

        adj = self._get_transitions(gid, rooms)
        grid = self._get_grid(gid)

        direct_rooms, direct_cost = self._find_room_path(src, dst, rooms, adj, collected, visited)

        # Evaluate unlocked Stag Station fast-travel assist when walking is long
        best_stag = None
        if gid == "hk1" and len(direct_rooms) > 6:
            unlocked_stags = [(pid, sc, cn) for (pid, sc, cn) in STAG_STATIONS_HK1 if pid in collected and sc in rooms]
            if len(unlocked_stags) >= 2:
                best_total = direct_cost - 3.8  # Only suggest Stag if it saves substantial travel
                for _, sc_a, cn_a in unlocked_stags:
                    r1, c1 = self._find_room_path(src, sc_a, rooms, adj, collected, visited)
                    if c1 >= best_total:
                        continue
                    for _, sc_b, cn_b in unlocked_stags:
                        if sc_a == sc_b:
                            continue
                        r2, c2 = self._find_room_path(sc_b, dst, rooms, adj, collected, visited)
                        if c1 + 1.1 + c2 < best_total:
                            best_total = c1 + 1.1 + c2
                            best_stag = (sc_a, cn_a, r1, sc_b, cn_b, r2)

        if best_stag is not None:
            sc_a, cn_a, r1, sc_b, cn_b, r2 = best_stag
            ax, ay = self._room_anchor(rooms[sc_a])
            bx, by = self._room_anchor(rooms[sc_b])
            pts1 = self._trace_corridor_walk(grid, r1, rooms, sfx, sfy, ax, ay)
            pts2 = self._trace_corridor_walk(grid, r2, rooms, bx, by, stx, sty)
            all_r = list(dict.fromkeys(r1 + r2))
            res = {
                "ok": True,
                "viaStag": f"{cn_a} ➔ {cn_b}",
                "rooms": all_r,
                "hopCount": max(0, len(r1) - 1 + len(r2) - 1),
                "segments": [
                    {"type": "walk", "points": pts1},
                    {"type": "stag", "points": [pts1[-1], pts2[0]], "label": f"🪲 鹿角虫：{cn_a} ➔ {cn_b}"},
                    {"type": "walk", "points": pts2},
                ],
            }
        else:
            pts = self._trace_corridor_walk(grid, direct_rooms, rooms, sfx, sfy, stx, sty)
            res = {
                "ok": True,
                "viaStag": "",
                "rooms": direct_rooms,
                "hopCount": max(0, len(direct_rooms) - 1),
                "segments": [{"type": "walk", "points": pts}],
            }

        with self._lock:
            if len(self._cache) > 512:
                self._cache.clear()
            self._cache[cache_key] = res
        return res


NAVIGATOR = CorridorNavigator()


def get_lan_ip() -> str:
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            s.connect(("8.8.8.8", 80))
            return s.getsockname()[0]
    except Exception:
        return "127.0.0.1"


def inspect_games() -> dict[str, Any]:
    now = time.time()
    out = []
    with STATE.lock:
        rx_map = dict(STATE.last_rx)
    for gid, g in GAMES.items():
        gdir: Path = g["dir"]
        installed = gdir.is_dir()
        bep_ok = (gdir / g["bepinex_check"]).exists() and (gdir / "BepInEx" / "core" / "BepInEx.dll").is_file()
        plugin_ok = (gdir / "BepInEx" / "plugins" / "HKLiveMapTelemetry.dll").is_file()
        out.append(
            {
                "id": gid,
                "name": g["name"],
                "cn": g["cn"],
                "subtitle": g["subtitle"],
                "appid": g["appid"],
                "runtime": g["runtime"],
                "installed": installed,
                "bepinexOk": bep_ok,
                "pluginOk": plugin_ok,
                "connected": (now - rx_map.get(gid, 0.0)) < 3.0,
                "launchOpt": g["launch_opt"],
            }
        )
    lan_ip = get_lan_ip()
    return {
        "games": out,
        "selected": STATE.selected_game,
        "localUrl": f"http://127.0.0.1:{HTTP_PORT}",
        "lanUrl": f"http://{lan_ip}:{HTTP_PORT}",
    }


def launch_game(gid: str) -> tuple[bool, str]:
    if gid not in GAMES:
        return False, "未知游戏 ID"
    g = GAMES[gid]
    if not g["dir"].is_dir():
        return False, f"未找到安装目录：{g['dir']}"
    STATE.selected_game = gid
    if IS_WINDOWS:
        try:
            os.startfile(f"steam://rungameid/{g['appid']}")  # type: ignore[attr-defined]
            return True, f"已请求 Steam 启动 {g['cn']}"
        except Exception as exc:
            return False, f"启动失败：{exc}"
    clean_env = {
        k: v
        for k, v in os.environ.items()
        if k.lower() not in ("http_proxy", "https_proxy", "all_proxy")
    }
    try:
        subprocess.Popen(
            ["steam", "-applaunch", g["appid"]],
            env=clean_env,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            start_new_session=True,
        )
        return True, f"已通过 Steam 启动 {g['cn']}"
    except FileNotFoundError:
        try:
            subprocess.Popen(
                ["xdg-open", f"steam://rungameid/{g['appid']}"],
                env=clean_env,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                start_new_session=True,
            )
            return True, f"已请求 Steam 启动 {g['cn']}"
        except Exception as exc:
            return False, f"启动失败：{exc}"
    except Exception as exc:
        return False, f"启动失败：{exc}"


def udp_listener() -> None:
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind((UDP_HOST, UDP_PORT))
    while True:
        try:
            data, _ = sock.recvfrom(65535)
            pkt = json.loads(data.decode("utf-8", errors="ignore"))
            if isinstance(pkt, dict):
                STATE.update_telemetry(pkt)
        except Exception:
            continue


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt: str, *args: Any) -> None:
        return

    def _send_json(self, obj: Any, status: int = HTTPStatus.OK) -> None:
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _read_json(self) -> dict[str, Any]:
        length = int(self.headers.get("Content-Length") or 0)
        if length <= 0 or length > 20 * 1024 * 1024:
            return {}
        raw = self.rfile.read(length)
        return json.loads(raw.decode("utf-8", errors="ignore"))

    def do_GET(self) -> None:
        parsed = urlparse(self.path)
        path = parsed.path

        if path in ("/", "/index.html"):
            html_path = STATIC_DIR / "index.html"
            body = html_path.read_bytes()
            self.send_response(HTTPStatus.OK)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(body)
            return

        if path == "/api/nav-path":
            qs = parse_qs(parsed.query)
            gid = (qs.get("game") or ["hk1"])[0]
            fsc = (qs.get("fromScene") or [""])[0]
            tsc = (qs.get("toScene") or [""])[0]
            def _flt(k: str) -> float | None:
                v = (qs.get(k) or [""])[0]
                try:
                    return float(v) if v != "" else None
                except ValueError:
                    return None
            self._send_json(
                NAVIGATOR.compute_route(gid, fsc, _flt("fx"), _flt("fy"), tsc, _flt("tx"), _flt("ty"))
            )
            return

        if path.startswith("/api/pins/"):
            gid = path[len("/api/pins/"):].replace(".json", "")
            pp = STATIC_DIR / f"pins_{gid}.json"
            if pp.is_file():
                body = pp.read_bytes()
                self.send_response(HTTPStatus.OK)
                self.send_header("Content-Type", "application/json; charset=utf-8")
                self.send_header("Content-Length", str(len(body)))
                self.send_header("Cache-Control", "no-store")
                self.end_headers()
                self.wfile.write(body)
                return
            self._send_json({"categories": [], "pins": []})
            return

        if path.startswith("/api/routes/"):
            gid = path[len("/api/routes/"):].replace(".json", "")
            rp = STATIC_DIR / f"routes_{gid}.json"
            if rp.is_file():
                body = rp.read_bytes()
                self.send_response(HTTPStatus.OK)
                self.send_header("Content-Type", "application/json; charset=utf-8")
                self.send_header("Content-Length", str(len(body)))
                self.send_header("Cache-Control", "no-store")
                self.end_headers()
                self.wfile.write(body)
                return
            self._send_json({"phases": []})
            return

        if path.startswith("/api/map-vector/"):
            gid = path[len("/api/map-vector/"):].replace(".json", "")
            if gid in GAMES:
                vp = _asset_file(gid, f"map_vector_{gid}.json")
                if vp.is_file():
                    body = vp.read_bytes()
                    self.send_response(HTTPStatus.OK)
                    self.send_header("Content-Type", "application/json; charset=utf-8")
                    self.send_header("Content-Length", str(len(body)))
                    self.send_header("Cache-Control", "no-store")
                    self.end_headers()
                    self.wfile.write(body)
                    return
            self.send_error(HTTPStatus.NOT_FOUND)
            return

        if path.startswith("/api/map-fill/"):
            gid = path[len("/api/map-fill/"):].replace(".png", "")
            if gid in GAMES:
                fp = _asset_file(gid, f"map_fill_{gid}.png")
                if fp.is_file():
                    body = fp.read_bytes()
                    self.send_response(HTTPStatus.OK)
                    self.send_header("Content-Type", "image/png")
                    self.send_header("Content-Length", str(len(body)))
                    self.send_header("Cache-Control", "no-store")
                    self.end_headers()
                    self.wfile.write(body)
                    return
            self.send_error(HTTPStatus.NOT_FOUND)
            return

        if path.startswith("/api/map-image/"):
            gid = path[len("/api/map-image/"):].replace(".png", "")
            if gid in GAMES:
                mp = _asset_file(gid, f"map_image_{gid}.png")
                if mp.is_file():
                    body = mp.read_bytes()
                    self.send_response(HTTPStatus.OK)
                    self.send_header("Content-Type", "image/png")
                    self.send_header("Content-Length", str(len(body)))
                    self.send_header("Cache-Control", "no-store")
                    self.end_headers()
                    self.wfile.write(body)
                    return
            self.send_error(HTTPStatus.NOT_FOUND)
            return

        if path.startswith("/api/sprite/"):
            parts = path[len("/api/sprite/"):].split("/", 1)
            if len(parts) == 2 and parts[0] in GAMES:
                gid, fname = parts[0], unquote(parts[1])
                if fname.endswith(".png"):
                    fname = fname[:-4]
                sp = SPRITES_DIR / gid / f"{safe_sprite_name(fname)}.png"
                if sp.is_file():
                    body = sp.read_bytes()
                    self.send_response(HTTPStatus.OK)
                    self.send_header("Content-Type", "image/png")
                    self.send_header("Content-Length", str(len(body)))
                    self.send_header("Cache-Control", "public, max-age=86400")
                    self.end_headers()
                    self.wfile.write(body)
                    return
            self.send_error(HTTPStatus.NOT_FOUND)
            return

        if path == "/api/room-detail":
            qs = parse_qs(parsed.query)
            gid = (qs.get("game") or [None])[0]
            self._send_json(STATE.get_room_detail(gid))
            return

        if path == "/api/games":
            self._send_json(inspect_games())
            return

        if path == "/api/state":
            q = parsed.query
            gid = None
            for part in q.split("&"):
                if part.startswith("game="):
                    gid = part.split("=", 1)[1]
            self._send_json(STATE.snapshot(gid))
            return

        if path == "/api/stream":
            q = parsed.query
            gid = None
            for part in q.split("&"):
                if part.startswith("game="):
                    gid = part.split("=", 1)[1]
            self.send_response(HTTPStatus.OK)
            self.send_header("Content-Type", "text/event-stream; charset=utf-8")
            self.send_header("Cache-Control", "no-cache")
            self.send_header("Connection", "keep-alive")
            self.end_headers()
            try:
                while True:
                    snap = STATE.snapshot(gid)
                    line = f"data: {json.dumps(snap, ensure_ascii=False)}\n\n".encode("utf-8")
                    self.wfile.write(line)
                    self.wfile.flush()
                    time.sleep(0.12 if snap["connected"] else 0.8)
            except (BrokenPipeError, ConnectionResetError, OSError):
                return

        self.send_error(HTTPStatus.NOT_FOUND)

    def do_POST(self) -> None:
        parsed = urlparse(self.path)
        path = parsed.path

        if path == "/api/map-image":
            try:
                data = self._read_json()
                gid = data.get("game")
                b64 = data.get("png")
                if gid in GAMES and isinstance(b64, str) and b64:
                    (CACHE_DIR / f"map_image_{gid}.png").write_bytes(base64.b64decode(b64))
                    meta = {
                        "minX": data.get("minX", 0),
                        "maxX": data.get("maxX", 1),
                        "minY": data.get("minY", 0),
                        "maxY": data.get("maxY", 1),
                        "ts": int(time.time() * 1000),
                    }
                    (CACHE_DIR / f"map_image_{gid}.json").write_text(json.dumps(meta), encoding="utf-8")
                    FLOOR_REFINER.invalidate(gid)
                    threading.Thread(target=build_vector_assets, args=(gid,), daemon=True).start()
                    self._send_json({"ok": True})
                    return
                self._send_json({"ok": False, "error": "invalid payload"}, HTTPStatus.BAD_REQUEST)
            except Exception as exc:
                self._send_json({"ok": False, "error": str(exc)}, HTTPStatus.BAD_REQUEST)
            return

        if path == "/api/sprites-batch":
            try:
                data = self._read_json()
                gid = data.get("game")
                sprites = data.get("sprites") or {}
                if gid in GAMES and isinstance(sprites, dict):
                    sdir = SPRITES_DIR / gid
                    sdir.mkdir(parents=True, exist_ok=True)
                    saved = 0
                    for rname, b64 in sprites.items():
                        if isinstance(b64, str) and b64:
                            (sdir / f"{safe_sprite_name(rname)}.png").write_bytes(base64.b64decode(b64))
                            saved += 1
                    self._send_json({"ok": True, "saved": saved})
                    return
                self._send_json({"ok": False, "error": "invalid payload"}, HTTPStatus.BAD_REQUEST)
            except Exception as exc:
                self._send_json({"ok": False, "error": str(exc)}, HTTPStatus.BAD_REQUEST)
            return

        if path == "/api/live-progress":
            try:
                data = self._read_json()
                gid = str(data.get("game") or "")
                if gid == "hk1":
                    slot = int(data.get("profileId") or 0)
                    if slot in (1, 2, 3, 4):
                        with STATE.lock:
                            if STATE.active_slot.get("hk1", 0) != slot:
                                STATE.active_slot["hk1"] = slot
                    cnt = PROGRESS_READER.update_live_progress(data)
                    self._send_json({"ok": True, "autoCount": cnt})
                    return
                self._send_json({"ok": False, "error": "unsupported game"}, HTTPStatus.BAD_REQUEST)
            except Exception as exc:
                self._send_json({"ok": False, "error": str(exc)}, HTTPStatus.BAD_REQUEST)
            return

        if path == "/api/room-detail":
            try:
                data = self._read_json()
                seq = STATE.update_room_detail(data)
                if seq > 0:
                    self._send_json({"ok": True, "seq": seq})
                else:
                    self._send_json({"ok": False, "error": "invalid room detail"}, HTTPStatus.BAD_REQUEST)
            except Exception as exc:
                self._send_json({"ok": False, "error": str(exc)}, HTTPStatus.BAD_REQUEST)
            return

        if path == "/api/map-layout":
            try:
                data = self._read_json()
                STATE.update_layout(data)
                self._send_json({"ok": True})
            except Exception as exc:
                self._send_json({"ok": False, "error": str(exc)}, HTTPStatus.BAD_REQUEST)
            return

        if path == "/api/select":
            data = self._read_json()
            gid = data.get("game")
            if gid in GAMES:
                STATE.selected_game = gid
                self._send_json({"ok": True, "game": gid})
            else:
                self._send_json({"ok": False, "error": "invalid game"}, HTTPStatus.BAD_REQUEST)
            return

        if path == "/api/launch":
            data = self._read_json()
            gid = data.get("game")
            ok, msg = launch_game(str(gid or ""))
            self._send_json({"ok": ok, "message": msg}, HTTPStatus.OK if ok else HTTPStatus.BAD_REQUEST)
            return

        if path == "/api/clear-trail":
            data = self._read_json()
            gid = str(data.get("game") or STATE.selected_game)
            STATE.clear_trail(gid)
            self._send_json({"ok": True})
            return

        if path == "/api/warp-bench":
            data = self._read_json()
            bench_id = str(data.get("benchId") or "").strip()
            scene = str(data.get("scene") or "").strip()
            if not bench_id and not scene:
                self._send_json({"ok": False, "message": "缺少长椅参数"}, HTTPStatus.BAD_REQUEST)
                return
            try:
                sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                sock.settimeout(1.5)
                msg = f"WARP_BENCH\t{bench_id}\t{scene}".encode("utf-8")
                sock.sendto(msg, ("127.0.0.1", 41940))
                reply, _ = sock.recvfrom(4096)
                sock.close()
                txt = reply.decode("utf-8", errors="ignore").strip()
                if txt.startswith("OK\t"):
                    self._send_json({"ok": True, "message": f"已传送至：{txt[3:]}"})
                else:
                    err = txt[4:] if txt.startswith("ERR\t") else txt
                    self._send_json({"ok": False, "message": err or "传送失败"})
            except socket.timeout:
                self._send_json({"ok": False, "message": "未检测到游戏内长椅插件响应，请确认《空洞骑士》已重启并进入存档"})
            except Exception as exc:
                self._send_json({"ok": False, "message": f"传送通信失败：{exc}"})
            return

        if path == "/api/shutdown":
            client_ip = (self.client_address[0] or "").strip()
            if client_ip not in ("127.0.0.1", "::1"):
                self._send_json({"ok": False, "error": "loopback only"}, HTTPStatus.FORBIDDEN)
                return
            self._send_json({"ok": True, "message": "正在退出…"})
            threading.Thread(target=self.server.shutdown, daemon=True).start()
            return

        self.send_error(HTTPStatus.NOT_FOUND)


def _is_game_running() -> bool:
    """Return True if Hollow Knight (or Silksong) appears to be running."""
    if IS_WINDOWS:
        flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
        for img in ("hollow_knight.exe", "Hollow Knight Silksong.exe"):
            try:
                out = subprocess.check_output(
                    ["tasklist", "/FI", f"IMAGENAME eq {img}", "/NH"],
                    stderr=subprocess.DEVNULL,
                    timeout=3,
                    creationflags=flags,
                ).decode("utf-8", errors="ignore").lower()
                if img.lower() in out:
                    return True
            except Exception:
                pass
        return False

    proc = Path("/proc")
    if not proc.is_dir():
        return False
    for entry in proc.iterdir():
        if not entry.name.isdigit():
            continue
        try:
            comm = (entry / "comm").read_text(encoding="utf-8", errors="ignore").lower()
            if "hollow_knight" in comm:
                return True
            cmdline = (entry / "cmdline").read_bytes().decode("utf-8", errors="ignore").lower()
            if "hollow_knight.exe" in cmdline or "hollow knight silksong" in cmdline:
                return True
        except OSError:
            continue
    return False


def _watch_game_exit(server: ThreadingHTTPServer, grace_sec: float = 6.0) -> None:
    """Exit the companion server automatically shortly after the game closes."""
    ever_seen = False
    gone_since: float | None = None
    while True:
        time.sleep(2.0)
        now = time.time()
        with STATE.lock:
            recent_pkt = any((now - rx) < 5.0 for rx in STATE.last_rx.values())
        alive = recent_pkt or _is_game_running()
        if alive:
            ever_seen = True
            gone_since = None
        elif ever_seen:
            if gone_since is None:
                gone_since = now
            elif now - gone_since >= grace_sec:
                print("[AutoExit] Game closed; shutting down HK Live Map Companion.", flush=True)
                try:
                    server.shutdown()
                    server.server_close()
                finally:
                    os._exit(0)


def main() -> None:
    global HTTP_HOST, HTTP_PORT
    is_frozen = bool(getattr(sys, "frozen", False))
    parser = argparse.ArgumentParser(description="Hollow Knight Live Map Companion Server")
    parser.add_argument("--host", default=os.environ.get("HK_MAP_HOST", HTTP_HOST), help="Bind host (default: 127.0.0.1)")
    parser.add_argument("--port", type=int, default=int(os.environ.get("HK_MAP_PORT", str(HTTP_PORT))), help="Bind port (default: 41938)")
    parser.add_argument("--open", action="store_true", help="Open the live map in the default browser")
    parser.add_argument("--no-open", action="store_true", help="Do not automatically open the browser")
    parser.add_argument("--skip-install", action="store_true", help="Skip automatic Windows BepInEx/plugin installation check")
    parser.add_argument("--auto-exit", action="store_true", help="Automatically exit when the game closes")
    parser.add_argument("--no-auto-exit", action="store_true", help="Keep running after the game closes")
    args = parser.parse_args()
    HTTP_HOST = args.host
    HTTP_PORT = args.port
    should_open = (args.open or is_frozen) and not args.no_open
    should_auto_exit = (args.auto_exit or is_frozen) and not args.no_auto_exit
    url = f"http://127.0.0.1:{HTTP_PORT}"

    # Single-instance guard: if already running, just open the map page and exit cleanly
    try:
        with socket.create_connection(("127.0.0.1", HTTP_PORT), timeout=0.35):
            print(f"HK Live Map Companion is already running on {url}; opening browser.", flush=True)
            if should_open:
                webbrowser.open(url)
            return
    except OSError:
        pass

    if IS_WINDOWS and not args.skip_install:
        try:
            ensure_windows_mods_installed()
        except Exception as exc:
            print(f"[AutoInstall] Unexpected error: {exc}", flush=True)

    for gid in GAMES:
        if (CACHE_DIR / f"map_image_{gid}.png").is_file() and not _asset_file(gid, f"map_vector_{gid}.json").is_file():
            build_vector_assets(gid)
    t = threading.Thread(target=udp_listener, daemon=True)
    t.start()
    server = ThreadingHTTPServer((HTTP_HOST, HTTP_PORT), Handler)
    if should_auto_exit:
        threading.Thread(target=_watch_game_exit, args=(server,), daemon=True).start()
    print(f"HK Live Map Companion running on {url} (bind {HTTP_HOST}:{HTTP_PORT}, UDP {UDP_PORT})", flush=True)
    if should_open:
        threading.Timer(0.6, lambda: webbrowser.open(url)).start()
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("\nShutting down...", flush=True)
        server.server_close()


if __name__ == "__main__":
    main()

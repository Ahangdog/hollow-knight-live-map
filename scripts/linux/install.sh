#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
GAME_DIR="${HK_GAME_DIR:-}"
BEPINEX_URL="https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.2/BepInEx_win_x64_5.4.23.2.zip"

usage() {
    cat <<'EOF'
用法: ./scripts/linux/install.sh [--game-dir "/path/to/Hollow Knight"]

自动执行:
  1. 定位 Steam 库中的 Hollow Knight 安装目录
  2. 如缺少 BepInEx 5 (x64)，自动下载安装到游戏目录
  3. 安装 HKLiveMapTelemetry.dll 与 HKBenchBossRespawn.dll
  4. 创建本地 Python .venv 并安装 Pillow
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --game-dir)
            GAME_DIR="${2:-}"
            shift 2
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "未知参数: $1" >&2
            usage >&2
            exit 1
            ;;
    esac
done

detect_game_dir() {
    python3 - <<'PY'
import pathlib, re
roots = [
    pathlib.Path.home() / ".local/share/Steam",
    pathlib.Path.home() / ".steam/steam",
    pathlib.Path.home() / ".steam/root",
    pathlib.Path.home() / ".var/app/com.valvesoftware.Steam/.local/share/Steam",
]
libs = []
seen = set()
def add(p):
    if p.is_dir():
        k = str(p.resolve()).lower()
        if k not in seen:
            seen.add(k)
            libs.append(p)
for r in roots:
    add(r)
    vdf = r / "steamapps" / "libraryfolders.vdf"
    if vdf.is_file():
        txt = vdf.read_text(encoding="utf-8", errors="ignore")
        for m in re.finditer(r'"path"\s*"([^"]+)"', txt):
            add(pathlib.Path(m.group(1).replace("\\\\", "\\")))
for lib in libs:
    cand = lib / "steamapps" / "common" / "Hollow Knight"
    if (cand / "hollow_knight.exe").is_file() or cand.is_dir():
        print(cand)
        raise SystemExit(0)
PY
}

if [[ -z "$GAME_DIR" ]]; then
    GAME_DIR="$(detect_game_dir || true)"
fi

if [[ -z "$GAME_DIR" || ! -d "$GAME_DIR" ]]; then
    read -r -p "未自动检测到空洞骑士目录，请输入 Hollow Knight 游戏根目录: " GAME_DIR
fi

if [[ ! -d "$GAME_DIR" ]]; then
    echo "错误: 目录不存在: $GAME_DIR" >&2
    exit 1
fi
echo "[1/3] 目标游戏目录: $GAME_DIR"

if [[ ! -f "$GAME_DIR/BepInEx/core/BepInEx.dll" || ! -f "$GAME_DIR/winhttp.dll" ]]; then
    echo "[2/3] 未检测到 BepInEx 5，正在从官方 GitHub Release 下载..."
    TMP_ZIP="$(mktemp --suffix=.zip)"
    trap 'rm -f "$TMP_ZIP"' EXIT
    curl -fSL -o "$TMP_ZIP" "$BEPINEX_URL"
    python3 -c 'import sys, zipfile; zipfile.ZipFile(sys.argv[1]).extractall(sys.argv[2])' "$TMP_ZIP" "$GAME_DIR"
    rm -f "$TMP_ZIP"
    trap - EXIT
else
    echo "[2/3] 已检测到 BepInEx 5，跳过下载。"
fi

mkdir -p "$GAME_DIR/BepInEx/plugins"
cp -f "$ROOT_DIR/prebuilt/plugins/HKLiveMapTelemetry.dll" "$GAME_DIR/BepInEx/plugins/"
cp -f "$ROOT_DIR/prebuilt/plugins/HKBenchBossRespawn.dll" "$GAME_DIR/BepInEx/plugins/"
echo "      已安装 HKLiveMapTelemetry.dll 与 HKBenchBossRespawn.dll"

echo "[3/3] 配置 Python 运行环境 (.venv)..."
if [[ ! -d "$ROOT_DIR/.venv" ]]; then
    python3 -m venv "$ROOT_DIR/.venv"
fi
"$ROOT_DIR/.venv/bin/pip" install --quiet --upgrade pip
"$ROOT_DIR/.venv/bin/pip" install --quiet -r "$ROOT_DIR/requirements.txt"

cat <<'EOF'

✅ 安装完成！
请在 Steam 中右键《Hollow Knight》→ 属性 → 启动选项，填入:
  WINEDLLOVERRIDES="winhttp=n,b" %command%

然后运行 ./scripts/linux/start.sh 即可启动实时地图（会自动打开浏览器）。
EOF

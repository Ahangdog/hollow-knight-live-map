# Hollow Knight Live Map & 112% Guided Walkthrough

实时联动《空洞骑士》（Hollow Knight）的网页端高精度矢量地图、**走廊内真实 GPS 导航**、**112% 全收集 + 47 Boss 顺序路线引导**与**网页长椅传送**工具。支持 **Windows** 与 **Linux / Steam Deck** 双平台无缝迁移。

> **English Summary**: Cross-platform (Windows & Linux) real-time companion map for *Hollow Knight* featuring 10 Hz live player tracking, 0.5 s in-memory progress sync (no bench wait), 721 verified map pins, a 110-step strict prerequisite-ordered 112% + all-boss walkthrough, corridor-centerline GPS routing, web-triggered bench warping, and `1`/`2` position-anchor hotkeys.

---

## 核心特性

- **10 Hz 实时定位 + 0.5 s 内存直连同步**：通过轻量 BepInEx 插件 `HKLiveMapTelemetry.dll` 实时推送位置、血量、灵魂、吉欧，以及内存中的 `PlayerData` / `SceneData` 收集状态。**野外刚拾取护符、碎片、幼虫或击败 Boss，无需坐长椅即可在 0.5 秒内自动打钩**。
- **721 项全要素核验数据**：涵盖 112% 全收集与 47 场官方 Boss，严格区分多物品同房间的独立物体 ID，避免串标与漏标。
- **110 步新手友好顺序路线**：所有“先打 Boss / 先拿技能开门 → 再领奖/坐长椅”均拆分为严格先后步骤（如先打螳螂领主 → 守卫开门领骄傲印记与螳螂村长椅），同场地掉落物自动显示 `🔒` 锁定并优先导航至 Boss。
- **真实走廊中心线 GPS 导航**：基于房间门禁与能力解锁状态进行寻路，未解锁的 Boss 门 / 钥匙门 / 暗影门绝不穿门指路；支持已解锁鹿角虫站换乘推荐。
- **网页长椅传送 + 位置锚点快捷键**（`HKBenchBossRespawn.dll`）：
  - 在网页端点击任意长椅或引导卡上的“传至最近长椅”即可安全传送。
  - 游戏内按 **`1`**（小键盘 `1` 或主键盘 `1`）记录当前位置，按 **`2`** 瞬移回记录点（支持同房与跨房）。
- **零个人数据 & 纯 Python 存档解密**：内置纯 Python AES-256-ECB 解密（Windows 无需 `openssl` 或额外加密库），自动解析 Steam `libraryfolders.vdf` 定位游戏与存档目录；同时预置高清底图与矢量图缓存，开箱即用。

---

## 快速上手（Windows）

1. 从 Release 下载 `HKLiveMap-Windows-x64.zip`（或 `HKLiveMap-Windows-x64-portable.zip`）并解压。
2. 双击运行 `install-mods.bat`：自动定位 Steam 中的《Hollow Knight》目录，按需下载 BepInEx 5（x64）并安装两个插件 DLL。
3. 双击运行 `start.bat`（或 Release 中的单文件 `HKLiveMap.exe`）：自动打开浏览器 `http://127.0.0.1:41938`。
4. 正常从 Steam 启动《Hollow Knight》进入存档即可实时联动。**Windows 无需修改 Steam 启动项**。

> 若使用 `portable.zip`（不含 `HKLiveMap.exe`），本机需安装 Python 3.10+，`start.bat` 会自动安装 `Pillow`。

---

## 快速上手（Linux / Steam Deck）

1. 解压 `HKLiveMap-Linux-x64.tar.gz`：
   ```bash
   tar -xzf HKLiveMap-Linux-x64.tar.gz
   cd hollow-knight-live-map
   ./scripts/linux/install.sh
   ```
2. 在 Steam 中右键 **Hollow Knight → 属性 → 启动选项**，填入：
   ```text
   WINEDLLOVERRIDES="winhttp=n,b" %command%
   ```
3. 运行启动脚本（会自动打开浏览器）：
   ```bash
   ./scripts/linux/start.sh
   ```

---

## 环境变量与命令行参数

| 参数 / 环境变量 | 说明 | 默认值 |
| --- | --- | --- |
| `--host` / `HK_MAP_HOST` | HTTP 监听地址（需局域网手机查看时设为 `0.0.0.0`） | `127.0.0.1` |
| `--port` / `HK_MAP_PORT` | HTTP 服务端口 | `41938` |
| `--open` | 启动后自动打开默认浏览器 | 关闭 |
| `HK_GAME_DIR` | 手动指定《Hollow Knight》安装目录 | 自动从 Steam 解析 |
| `HK_SAVE_DIR` | 手动指定存档目录（含 `user*.dat`） | 自动按系统探测 |

本地通信端口：UDP `41937`（游戏 → 地图实时遥测）、UDP `41940`（地图 → 游戏长椅传送指令），仅绑定 `127.0.0.1`。

---

## 目录结构

```text
hollow-knight-live-map/
├── app/
│   ├── server.py              # 跨平台后端（自动探测 Steam、纯 Python AES 解密、走廊 GPS）
│   └── static/                # 前端界面、721 要素库、110 步路线与房间门图
├── assets/hk1/                # 预生成高清地图底图与矢量路径缓存（不含任何个人进度）
├── plugins/
│   ├── HKLiveMapTelemetry/    # 10 Hz 坐标 + 0.5 s 内存直连同步插件（C# / BepInEx）
│   └── HKBenchBossRespawn/    # 网页长椅传送 + 1/2 位置锚点插件（C# / BepInEx）
├── prebuilt/plugins/          # 确定性无调试符号预编译 DLL
├── scripts/
│   ├── linux/                 # install.sh / start.sh
│   ├── windows/               # install-mods.bat / start.bat
│   └── build-release.sh       # 本地打包双平台压缩包
└── .github/workflows/
    └── release.yml            # GitHub Actions 自动构建 Windows .exe 与 Linux .tar.gz
```

---

## 从源码构建

### 构建 BepInEx 插件

```bash
dotnet build plugins/HKLiveMapTelemetry/HKLiveMapTelemetry.csproj -c Release -p:HK_DIR="/path/to/Hollow Knight"
dotnet build plugins/HKBenchBossRespawn/HKBenchBossRespawn.csproj -c Release -p:HK_DIR="/path/to/Hollow Knight"
```

### 打包双平台发行包

```bash
bash scripts/build-release.sh
# 输出 dist/HKLiveMap-Linux-x64.tar.gz 与 dist/HKLiveMap-Windows-x64-portable.zip
```

推送 `v*` 标签到 GitHub 后，Actions 会自动在 `windows-latest` 构建单文件 `HKLiveMap.exe` 并在 `ubuntu-latest` 构建 Linux 包并发布至 GitHub Releases。

---

## 隐私与安全说明

- 本仓库不包含任何个人存档、轨迹、邮箱、本机路径或局域网信息。
- 运行时产生的缓存、轨迹与进度仅保存在本地用户目录（Linux: `~/.cache/hk-live-map`，Windows: `%LOCALAPPDATA%\hk-live-map`）。
- 本项目为非官方粉丝工具，与 Team Cherry 无关联。

## License

[MIT](./LICENSE)

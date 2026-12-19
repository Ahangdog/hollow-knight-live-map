# Hollow Knight Live Map

《空洞骑士》实时网页地图工具，支持 **Windows** 和 **Linux / Steam Deck**。

## 主要功能

- **实时定位与收集同步**：跟随角色位置，捡到护符、碎片、幼虫或击败 Boss 后自动打钩，无需坐长椅保存。
- **112% 全收集 & 全 Boss 顺序路线**：按新手友好顺序拆解门禁与能力前置（如先打 Boss 开门再领奖），同房战利品自动标注顺序。
- **走廊路线导航**：沿实际房间通道规划路线，未解锁的门不会穿门指路；支持已解锁鹿角虫站换乘提示。
- **网页长椅传送 & 快捷锚点**：可在网页点击长椅直接传送；游戏内按 `1` 记录当前位置，按 `2` 瞬移回去。

## 界面预览

**专注模式 & 走廊导航**：只显示当前目标与实际可走路线，实时提示下一步去哪拿什么。

![专注模式与走廊导航](docs/screenshots/01-corridor-gps.png)

**112% 全收集 & 全 Boss 顺序路线**：9 大阶段 110 步拆解，按能力与门禁顺序推进。

![112% 顺序路线面板](docs/screenshots/02-route-drawer.png)

**全图总览 & 网页长椅传送**：全圣巢资源点一览，点击任意长椅即可游戏内直达。

![全图总览与长椅传送](docs/screenshots/03-full-map-bench.png)

## Windows 使用

1. 在 [Releases](../../releases) 下载 `HKLiveMap-Windows-x64.zip` 并解压，会得到 `HollowKnightLiveMap` 文件夹。
2. 双击 **`HKLiveMap.exe`** 即可：
   - 后台静默运行，**不保留黑框 CMD 窗口**。
   - 首次运行会自动查找 Steam 中的《Hollow Knight》并安装插件；**已安装会自动跳过**。
   - 自动打开浏览器地图页面，启动游戏即可联动；**关闭游戏后地图服务会自动退出**。

## Linux / Steam Deck 使用

1. 下载并解压 `HKLiveMap-Linux-x64.tar.gz`，运行安装脚本：
   ```bash
   ./scripts/linux/install.sh
   ```
2. 在 Steam 中右键 **Hollow Knight → 属性 → 启动选项**，填入：
   ```text
   WINEDLLOVERRIDES="winhttp=n,b" %command%
   ```
3. 运行 `./scripts/linux/start.sh` 打开地图并启动游戏即可。

## License

[MIT](./LICENSE)

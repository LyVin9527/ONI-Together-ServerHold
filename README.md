<div align="center">

<img src="docs/assets/workshop-preview.png" alt="ONI Together 共享宇宙与专用服务器封面" width="760" />

# 缺氧联机增强版 · ONI Together (`Server Hold`)

**基于上游 [Lyraedan/Oxygen_Not_Included_Together](https://github.com/Lyraedan/Oxygen_Not_Included_Together) 的服务器模式与共享宇宙增强分支**

[![Protocol](https://img.shields.io/badge/Protocol-39-0ea5e9?style=flat-square)](#版本与协议说明)
[![Game Build](https://img.shields.io/badge/ONI-U60%20(min%20764025)-14b8a6?style=flat-square)](#版本与协议说明)
[![Platform](https://img.shields.io/badge/Platform-Windows%20x64-3b82f6?style=flat-square)](#三种快速开始方式)
[![Runtime](https://img.shields.io/badge/Runtime-Mono%20%E2%86%94%20OniMoono-f59e0b?style=flat-square)](#纯净发布与-onimoono-说明)
[![Release](https://img.shields.io/badge/Release-v0.8.1--p39-6366f1?style=flat-square)](docs/release/GITHUB_RELEASE_NOTES.md)
[![License](https://img.shields.io/badge/License-Source--Available%20(v1.0)-ef4444?style=flat-square)](LICENSE.md)

**简体中文** | [English](README.en.md)

</div>

---

> [!IMPORTANT]
> **致谢与协议声明**：本项目是 [Lyraedan/Oxygen_Not_Included_Together](https://github.com/Lyraedan/Oxygen_Not_Included_Together)（上游 `v0.8.1` / 创意工坊 [`3630759126`](https://steamcommunity.com/sharedfiles/filedetails/?id=3630759126)）的维护与增强分支，版权归上游作者 **Luke Rapkin (Lyraedan)** 与各贡献者所有。仓库采用 **[Lyraedan ONI Together License v1.0](LICENSE.md)**（**Source-Available 源代码公开协议，非开源协议**）：允许公开托管源代码，但**未经上游维护者明确书面许可，禁止公开分发编译后的二进制安装包或创意工坊条目**。

---

## 核心特性总览

本分支面向**亲友协作与长期常驻联机**设计，重点增强了多星协作、专用服务器运维以及高帧率/低延迟同步：

| 模块 | 核心能力 | 实测 / 技术规格 |
| :--- | :--- | :--- |
| **服务器模式 (Server Mode)** | 7×24h 权威主机、随时进出（Hot-Join）、无中断加入、掉线自动暂停、无人自动冻结 | `64-bit` 单调时钟 (`MonotonicClock`) 零漂移；幽灵主机净化；支持 `OniMoono` 无头运行与原版 Unity Mono 双运行时 |
| **共享宇宙 (6–24 颗可控布局)** | 同一 Spaced Out 星团内每位玩家认领一颗母星，独立打印舱计时、按玩家研究队列、按玩家作息表与跨星打印舱互寄 | 内置 **11 套星团布局**：2–5 母星（12–15 星）、标准 6 母星（16 星）、8 母星经典（24 星）、大型 12 母星（32 星），含小卫星 / 经典大星 / 混合风格 |
| **单星独立暂停与无感热回档** | 每颗星球拥有独立的暂停/冻结状态与独立昼夜时钟；支持单颗母星独立回档，不重启整服、不打断其他星球玩家 | `LiveWorldSwapService` 在线替换单星区块与状态（失败自动回退全服重载）；支持多人 Quick-SL 检查点（`Ctrl+F5` / `Ctrl+F9`） |
| **Sim-Edge 64-Tick 与管道冻结** | 64-Tick 权威网络轮询 + 格子/管道/自动化在原生步边缘发送 + 有序格子流（`CellOrderFilter`）+ 逻辑 Tick 合包 + 管道冻结重相位 | 1× 视口格子端到端延迟较原定时器显著降低（本机 60 fps 实测 P50 20–28 ms，3× P50/P95 27/54 ms）；三层真空防倒灌与低质量液滴阈值 |
| **B0 客户端原生镜像** | `ClientNativeMirror` 冻结客户端本地原生步进，由中央写白名单 + 1 Hz 建筑/物品温度与 DLC1 辐射补同步流接管 | 大型存档 3× 倍速实测客户端帧率 **51.3 fps**（关闭镜像对比为 14.7 fps）；支持 `synccfg nativemirror=0/1` 在线切换 |
| **Web 控制看板 (`tools/web-panel`)** | Node.js 24 单端口控制台（零原生 `node-gyp` 依赖）：多存档库、5 步创世向导、ECharts 实时/历史监控、玩家/星球矩阵、日志检索与备份回档 | 默认鉴权 Cookie + `scrypt` 哈希 + 防爆破限流；内部桥接 `127.0.0.1:18081` 严禁暴露公网 |

---

## 服务器模式 Web 控制看板演示

![服务器模式 Web 控制台界面截图](docs/assets/web-panel-poster.png)

> *静态实拍：服务器模式 Web 控制台总览看板（1280×720，展示实时 KPI、FPS / 耗时 / 内存与网络遥测 ECharts 图表，100% 脱敏模拟数据）。*

![服务器模式 Web 控制看板演示](docs/assets/web-panel-demo.gif)

> *动态演示：基于真实 `tools/web-panel` 界面录制的循环动画（1280×720，约 1.13 MB，依次展示：多存档库总览 → KPI 与 FPS/内存/网络带宽 ECharts 图表 → 在线玩家与星球状态矩阵 → 实体普查与单星备份回档 → 诊断日志检索与实时控制台）。**演示画面使用 100% 脱敏模拟数据**（`示范星系-Demo`、`play.example.com:7877`、`100.64.0.5:7877`、`192.168.1.100:7877`）。*

---

## 纯净发布与 OniMoono 说明

> [!NOTE]
> **零捆绑第三方 Mod & 双运行时互通**
> 1. **纯净 Mod 包**：本分支发布工具只打包、启用 **`ONI_Together_dev`** 本身，**不包含** `DGSM2`、`BetterInfoCards`、`BiggerCameraZoomOut`、`Blueprints fixed` 等任何第三方 QoL Mod。源码对 `DGSM` / `Blueprints` 仅有运行时反射软桥接，**零硬依赖**；同时建议联机时避开已知冲突 Mod（如 `Mod Updater`、`Build Over Plants`、`High Pressure Applications`）。
> 2. **关于 `oni-moono` (`v2026.12.04.01`)**：
>    - 脚本引用的 `oni-moono-2026.12.04.01-windows-x64.zip` 为上游 **[tigin-backwards/oni-moono](https://github.com/tigin-backwards/oni-moono/releases/tag/v2026.12.04.01)**（创意工坊 [`3837112063`](https://steamcommunity.com/sharedfiles/filedetails/?id=3837112063)）的 **100% 官方未修改发行包**（SHA-256 `d2c064c3e732b876a59b99aca2d285d6539052fbd962bd9ae8621878e9e19a6e`，306/306 校验通过）。
>    - 因 `oni-moono` 版权为 `All Rights Reserved`，**公共仓库、GitHub Releases 与创意工坊均不会重新上传 `oni-moono` 二进制**。Windows 一键脚本会从官方 Release 自动下载并校验 SHA-256（也支持通过 `-MoonoZip` 指定本地离线包）。
>    - 官方标准版 `v2026.12.04.01` 不含私有研究分支的 `--dedicated-server` 扩展运行时（`DedicatedServerRuntime`）；脚本会自动检测并使用官方 `--headless --run-home ...` + `ONI_TOGETHER_DEDICATED=1` 启动，兼容稳定。
>    - **联机安全配置**：脚本会自动以 **UTF-8 无 BOM** 写入 `settings.json`，设置 `"sandbox": "off"` 并锁定 8 项影响多人一致性的 `gameTweaks` 为 `false`（详见 [AGENT_INSTALL.md](docs/release/AGENT_INSTALL.md)）。
> 3. **Mono ↔ Moono 跨运行时互通**：`ONI_Together.dll` **不强依赖** `oni-moono`，使用跨运行时一致的 FNV-1a 哈希与动态 Shader 包选择。**房主和朋友可以自由混用原版 Unity Mono 与 `oni-moono` 联机。**

---

## 三种快速开始方式

> **前置要求**：主机与所有客户端必须使用**同一版《缺氧》**（已验证 U60-764961，最低声明 `764025`）、**完全一致的 DLC 组合**、以及**完全一致的 `ONI_Together.dll`（Protocol 39）**。

<details open>
<summary><b>方式 1：AI Agent 一键安装（推荐给小白 · 豆包 / ChatGPT / Claude / Cursor / Antigravity）</b></summary>

把下面这段话直接复制发给你的 AI 助手（并附上本仓库或 `docs/release/AGENT_INSTALL.md` 链接 / 解压目录）：

```text
请严格按 docs/release/AGENT_INSTALL.md 的确定性清单，在这台 Windows 电脑上帮我安装并校验 ONI Together（Protocol 39）。
要求：
1. 自动探测《缺氧》Steam 安装目录，先检查并提示我关闭正在运行的 OxygenNotIncluded.exe / OniMoono.exe。
2. 只安装并启用纯净的 ONI_Together_dev（校验 ONI_Together.dll SHA-256），不要安装或启用任何第三方 QoL Mod。
3. 询问我是否需要可选安装官方原版 oni-moono v2026.12.04.01；若需要，从官方 Release 下载并校验 SHA-256，且以 UTF-8 无 BOM 合并写入 8 项联机安全 gameTweaks=false 与 "sandbox":"off"（保留我原有其他设置）。
4. 询问我要启动「房主模式（Listen Host，默认 8090/8091）」还是「专用服务器模式（默认 7777/7778，可选 Web 面板 18080）」，并按对应 CLI 参数执行、检查防火墙与输出结果。
5. 每一步执行前后都给我简短的成功/失败校验结果，严禁覆盖我的个人存档或修改与本 Mod 无关的配置。
```

完整可执行清单、哈希校验与回滚步骤见 👉 **[docs/release/AGENT_INSTALL.md](docs/release/AGENT_INSTALL.md)**。

</details>

<details>
<summary><b>方式 2：Windows 一键开专用服务器模式（7×24h 常驻服）</b></summary>

将发布包解压到独立目录（不要放进个人 `Documents\Klei\OxygenNotIncluded`），双击运行：

```text
一键启动-专用服务器.bat
```

或使用 PowerShell 命令行（适合自动化与 AI Agent 调用）：

```powershell
# 初始化环境 + 配置防火墙 + 自动下载校验官方 oni-moono + 新建 6 母星共享宇宙并启动（带本机 Web 面板）
.\start_dedicated_server_wizard.ps1 -Mode setup -AutoNew -Homes 6 -Port 7777 -ConfigureFirewall -WithWebPanel

# 日常启动 / 查看状态 / 优雅停服（自动 /save + /stop）
.\start_dedicated_server_wizard.ps1 -Mode start -Port 7777
.\start_dedicated_server_wizard.ps1 -Mode status
.\start_dedicated_server_wizard.ps1 -Mode stop
```

常用参数一览：`-NoMoono`（改用原版 Unity Mono）、`-MoonoZip <路径>`（离线包）、`-SaveName <存档名>`、`-Seed <种子>`、`-MaxPlayers 8`、`-LanWebPanel`（将 Web 面板绑定 `0.0.0.0:18080` 并在开启 `-ConfigureFirewall` 时放行 TCP `18080`）、`-NoWatchdog`、`-CreateShortcut`。

> **安全提醒**：启用 `-LanWebPanel` 后请立即设置强密码，优先通过局域网或 Tailscale/ZeroTier/HTTPS 反代访问；**切勿将内部桥接端口 `127.0.0.1:18081` 映射到路由器或公网**。

完整运维、端口转发、组网与单星热回档教程见 👉 **[docs/release/WINDOWS_HOSTING_GUIDE.md](docs/release/WINDOWS_HOSTING_GUIDE.md)**。

</details>

<details>
<summary><b>方式 3：Windows 不开服房主模式（Listen Host · 边玩边当房主）</b></summary>

适合和朋友约时间联机、不想常驻专用服务器的场景。双击运行：

```text
一键启动-房主模式.bat
```

或使用命令行：

```powershell
# 安装/校验 Mod（默认保留你原有其他 Mod，发现重复 ONI_Together 或冲突 Mod 会警告）
.\start_host_listen.ps1 -Mode setup -ConfigureFirewall

# 启动游戏（若已装 oni-moono，会自动带上 SteamAppId=457140 与 -- "<GameDir>\OxygenNotIncluded.exe" 避免 90s 卡顿）
.\start_host_listen.ps1 -Mode launch

# 日常仅更新 Mod / 一键还原安装前 mods.json
.\一键更新Mod.bat
.\start_host_listen.ps1 -Mode restore
```

进游戏后：**主菜单 → 联机 → 新建共享宇宙 / 继续已有的服**：
- **Steam 好友直连**：选 Steam 大厅模式，好友列表直接点「加入游戏」——**无需端口转发**。
- **LAN / IP 直连**：选局域网 / IP 模式（默认端口 **`8090`**），主机需在防火墙放行 `UDP 8090` 与 `TCP 8091`。

</details>

---

## 网络架构与端口一览

```mermaid
flowchart LR
    subgraph Clients["客户端（原版 Mono 或 OniMoono）"]
        C1["玩家 A"]
        C2["玩家 B"]
    end

    subgraph Net["组网方式"]
        SRelay["Steamworks P2P 中继<br/>（无需端口转发）"]
        Direct["局域网 / 公网转发 /<br/>Tailscale / ZeroTier"]
    end

    subgraph Host["Windows 主机 / 专用服务器"]
        Game["ONI Together 核心<br/>(LiteNetLib + TCP 存档流)"]
        Bridge["内部 Web Bridge<br/>127.0.0.1:18081<br/>（仅本机回环，严禁暴露）"]
        Panel["可选 Web 控制看板<br/>tools/web-panel<br/>TCP 18080"]
    end

    C1 --> SRelay --> Game
    C2 --> Direct -->|"UDP 游戏流量 + TCP(port+1) 存档"| Game
    Game --- Bridge
    Bridge --- Panel
    Admin["管理员浏览器<br/>(局域网 / Tailscale / HTTPS 反代)"] -.->|"可选 TCP 18080（强密码鉴权）"| Panel
```

| 场景 / 服务 | 协议与默认端口 | 是否需要防火墙/转发 | 说明 |
| :--- | :--- | :--- | :--- |
| **专用服务器 — 游戏同步** | **UDP `7777`** | 是（入站） | LiteNetLib 实时同步；代码默认值 `DedicatedServerConfigData.DefaultPort = 7777` |
| **专用服务器 — 存档传输** | **TCP `7778`** | 是（入站） | `TcpFileTransferServer` 固定使用 `游戏端口 + 1`，用于首次加入/硬同步传档 |
| **Web 面板托管专服默认端口** | **UDP `7877` / TCP `7878`** | 是（若用面板默认） | `tools/web-panel/server/src/config.ts` 默认 `gamePort = 7877`，与向导 `7777` 不同，部署时保持两端配置一致即可 |
| **房主模式 (Listen Host)** | **UDP `8090` / TCP `8091`** | 仅直连/IP 模式需要 | `LanSettings.Port` 默认 `8090`（`+1` 为 `8091`）；启动器 `start_host_listen.ps1` 默认同此 |
| **Steamworks P2P 大厅** | Steam Relay | **否** | 走 Steam NAT 穿透/中继，亲友互加好友即可直连 |
| **Web 控制看板（可选）** | **TCP `18080`** | 按需（仅管理端） | 向导默认 `127.0.0.1:18080`；加 `-LanWebPanel` 监听 `0.0.0.0:18080`，建议配强密码 + HTTPS 反代或 Tailscale |
| **专用服内部桥接 Bridge** | **`127.0.0.1:18081`** | **严禁放行 / 严禁映射** | 仅用于游戏进程与同机 Web 面板通信（`DedicatedWebBridge`），禁止暴露到局域网或公网 |

> **跨公网组网建议**：没有公网 IPv4 或不想折腾路由器端口转发时，推荐主机与朋友加入同一个 **Tailscale** 或 **ZeroTier** 虚拟局域网（例如文档中的示例地址 `100.64.0.5`），直连对应游戏端口即可。

---

## Steam 创意工坊

- **上游原始工坊页面**：[Steam Workshop `3630759126`](https://steamcommunity.com/sharedfiles/filedetails/?id=3630759126)（本分支已采用独立 `staticID: ONI_Together_ServerHold` 并禁用上游工坊自动更新检查，但因 Harmony Patch 互斥，仍请勿与上游原版同时启用）。
- **本分支独立工坊上架状态**：筹备中（需先取得上游书面许可后公开上传；`staticID` 已定案为方案 B `ONI_Together_ServerHold`；设置与 `player_key.txt` 仍按程序集名保存在 `mods/config/ONI_Together/`，升级无需迁移）。
- 完整创意工坊中英文介绍文本、订阅兼容说明（纯净 Mod / 无 `.exe` / 无 Moono）及维护者上架检查表见 👉 **[docs/release/STEAM_WORKSHOP.md](docs/release/STEAM_WORKSHOP.md)**。

---

## 版本与协议说明

- **公开仓库说明**：本公开源码仓库地址为 [LyVin9527/ONI-Together-ServerHold](https://github.com/LyVin9527/ONI-Together-ServerHold)（默认分支 `main`，**零历史泄漏纯净源码导出**，旧开发仓库已转私密），不包含任何编译产物、个人服务器信息、日志、私有密钥或 `oni-moono` 二进制。
- **当前分支**：`main`（基于上游 `v0.8.1` / `450822e0`）
- **发布基线**：Protocol 39 / 独立分支身份（`Option B`）
- **协议版本**：`ProtocolCompatibility.CurrentProtocolVersion = 39`（强校验协议号 + `PacketFingerprint`，不同构建禁止混联）
- **Mod 标识**：`title: Oxygen Not Included Together (Server Hold)`、`staticID: ONI_Together_ServerHold`、`description: Server Mode & Shared Universe fork of Oxygen Not Included Together (based on upstream by Lyraedan).`、`version: 0.8.1-alpha`、`minimumSupportedBuild: 764025`、`APIVersion: 2`（程序集保持 `ONI_Together.dll` 以兼容现有存档与 Harmony 引用；已禁用上游 `3630759126` 自动更新检查；设置与 LAN 身份键保存在 `mods/config/ONI_Together/`，按程序集名不随 `staticID` 变，升级无需迁移）
- **干净脱敏 `ONI_Together.dll` SHA-256（`<Deterministic>` + `<PathMap>`，0 构建机路径）**：`521db1d4f7db4d5aeb98fc13a47f59c449c51fb7d8a87326b85c05aa64a37f89`（`8,379,904` 字节；排除 `.pdb`）
- **参考 `oni-moono` 官方包 SHA-256（`v2026.12.04.01`）**：`d2c064c3e732b876a59b99aca2d285d6539052fbd962bd9ae8621878e9e19a6e`（`45,870,207` 字节，不随本仓库分发）

---

## 从源码构建（开发者简述）

1. 安装 `.NET SDK`（`ONI_Together` 目标为 `netstandard2.1`，核心单测 `tests/ONI_Together.Core.Tests` 目标为 `net8.0`；Linux 环境运行 publicizer/refasmer 时需设置 `DOTNET_ROLL_FORWARD=Major`）。
2. 复制 `Directory.Build.props.default` 为 `Directory.Build.props.user`（已在 `.gitignore` 中忽略），填入你本机的游戏 `Managed` 目录和输出 `ModFolder`：
   ```xml
   <GameLibsFolder>C:\Program Files (x86)\Steam\steamapps\common\OxygenNotIncluded\OxygenNotIncluded_Data\Managed</GameLibsFolder>
   <ModFolder>C:\Users\<YourUser>\Documents\Klei\OxygenNotIncluded\mods\Dev</ModFolder>
   ```
3. 执行构建与纯托管核心测试（公开发布构建时建议附加 `-p:Deterministic=true` 及 `<PathMap>` 消除本地源码路径，并排除 `.pdb` / `*.pot`）：
   ```bash
   dotnet tool restore
   dotnet build ONI_Together/ONI_Together.csproj -c Release
   dotnet test tests/ONI_Together.Core.Tests/ONI_Together.Core.Tests.csproj -c Release
   ```
4. 可选 Web 控制看板（需要 Node.js 24，零原生 C++ 编译依赖）：参见 [`tools/web-panel/README.md`](tools/web-panel/README.md)。

---

## 常见问题 (FAQ)

<details>
<summary><b>Q1：提示协议版本不符或 PacketFingerprint 不匹配？</b></summary>

所有玩家（主机与客户端）必须安装完全相同构建的 `ONI_Together.dll`（当前 `Protocol 39`）。请全部运行 `一键更新Mod.bat` 并核对 `SHA256SUMS.txt` 中的 DLL 哈希。
</details>

<details>
<summary><b>Q2：朋友通过 IP/Tailscale 连不上或卡在下载存档？</b></summary>

检查三件事：① 主机是否同时放行了 **UDP 游戏端口**（专服 `7777` 或 `7877` / 房主 `8090`）与 **TCP 存档端口（`+1`）**；② 双方填的端口号是否一致；③ 是否处于同一 Tailscale/ZeroTier 虚拟网且 `ping` 可通。若无端口转发条件，房主模式推荐直接走 **Steam 好友直连**。
</details>

<details>
<summary><b>Q3：不用 OniMoono 能玩吗？会和用 Moono 的朋友冲突吗？</b></summary>

完全可以。`ONI_Together.dll` 不依赖 Moono，原版 Unity Mono 与 `oni-moono` **互通**。只需在启动脚本加 `-NoMoono` 即可走原版运行时；使用 Moono 时请务必保留脚本写入的 8 项 MP 安全 `gameTweaks: false` 与 `"sandbox": "off"`。
</details>

<details>
<summary><b>Q4：使用 OniMoono 启动时卡在 SteamClient 约 90 秒？</b></summary>

直接双击 `OniMoono.exe` 未传入游戏路径会触发等待。请使用本仓库提供的 `一键启动-房主模式.bat`（会自动带上 `SteamAppId=457140` 和 `-- "<GameDir>\OxygenNotIncluded.exe"`），或在 Steam 启动项中设置 `"<OniMoono路径>" -- %command%`。
</details>

<details>
<summary><b>Q5：遇到报错或同步异常如何反馈？</b></summary>

请保留报错时间点、复现步骤，并附上游戏日志 `%USERPROFILE%\AppData\LocalLow\Klei\Oxygen Not Included\Player.log`（或专服 `logs/` 目录），以及 `Shift+F3` 同步监控 HUD 的截图（注意提交公开 Issue 前先脱敏日志中的 IP/存档路径）。
</details>

---

## 文档导航

- [AI Agent 一键安装与启动执行手册 (`docs/release/AGENT_INSTALL.md`)](docs/release/AGENT_INSTALL.md)
- [Windows 开服、组网与运维指南 (`docs/release/WINDOWS_HOSTING_GUIDE.md`)](docs/release/WINDOWS_HOSTING_GUIDE.md)
- [GitHub Release 发布说明 (`docs/release/GITHUB_RELEASE_NOTES.md`)](docs/release/GITHUB_RELEASE_NOTES.md)
- [Steam 创意工坊文案与上架清单 (`docs/release/STEAM_WORKSHOP.md`)](docs/release/STEAM_WORKSHOP.md)
- [Web 控制台说明 (`tools/web-panel/README.md`)](tools/web-panel/README.md)
- [共享宇宙玩家指南（历史参考）(`docs/guide/shared-universe-guide.zh.md`)](docs/guide/shared-universe-guide.zh.md)

## 致谢与许可证

- 上游项目：[Lyraedan/Oxygen_Not_Included_Together](https://github.com/Lyraedan/Oxygen_Not_Included_Together)（Copyright © 2025–2026 Luke Rapkin / Lyraedan）
- 可选高性能运行时引用：[tigin-backwards/oni-moono](https://github.com/tigin-backwards/oni-moono)（All Rights Reserved，非本仓库分发）
- 许可证：**[Lyraedan ONI Together License v1.0](LICENSE.md)**（Source-Available，非开源协议；公开发布编译包须取得上游明确书面许可）

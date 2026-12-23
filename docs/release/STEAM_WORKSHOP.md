# Steam 创意工坊详情页文案与维护者上架清单

> 本文档包含可直接复制到 Steam 创意工坊详情页的 **中英文说明**，以及上线前的 **维护者合规与技术检查表**（与 `tools/release/steam_workshop/WORKSHOP_CHECKLIST.md` 配套）。

> [!CAUTION]
> **上架前合规红线**：上游 [LICENSE.md](../../LICENSE.md)（`Lyraedan ONI Together License v1.0`）是源代码公开协议（**非开源协议**），**未经上游维护者 `Lyraedan` 明确书面许可，不得向 Steam 创意工坊上传编译后的 Fork 条目**。同时 `oni-moono`（版权 `All Rights Reserved`）**严禁**随创意工坊包上传。

---

## 一、Steam 创意工坊详情页（中文 · 直接复制）

```text
[h1]缺氧联机增强版 · ONI Together (Server Hold)[/h1]
基于上游 Lyraedan/Oxygen_Not_Included_Together (v0.8.1 / 创意工坊 3630759126) 的联机增强分支，面向亲友协作与长期常驻专用服务器设计。

[b]staticID：ONI_Together_ServerHold | 协议版本：Protocol 39 | 最低支持构建：764025（实测 U60-764961） | APIVersion: 2[/b]
⚠️ 主机与所有客户端必须使用完全一致的 Mod 构建（Protocol 39）与完全一致的 DLC 组合；虽已使用独立 staticID 并禁用上游自动更新检查，因 Harmony Patch 互斥，仍请勿与上游原版 3630759126 同时启用！

[h2]✨ 核心特性[/h2]
[list]
[*] [b]共享宇宙（11 套星团布局，12–32 颗星球 / 最高 12 位母星）[/b]：同一 Spaced Out 星团内每人认领一颗母星，独立打印舱计时、按玩家研究队列、按玩家作息表，以及跨星打印舱互寄。
[*] [b]服务器模式（7×24h 常驻权威主机）[/b]：无中断热加入（Hot-Join）、掉线自动暂停、无人自动冻结，支持搭配官方 oni-moono 无头运行与 Web 控制看板。
[*] [b]单星独立暂停与无感热回档[/b]：每颗星球拥有独立的暂停/冻结状态与独立昼夜时钟；单星回档无需重启整服、不打断其他星球玩家（支持 Ctrl+F5 / Ctrl+F9 快速检查点）。
[*] [b]Sim-Edge 64-Tick & B0 客户端原生镜像[/b]：原生步边缘同步格子/气液管道/自动化、管道冻结重相位、三层真空防倒灌，以及 1 Hz 温度/DLC1 辐射补同步流；大型存档 3× 倍速客户端更流畅。
[/list]

[h2]🧩 纯净包与运行时兼容（Mono ↔ Moono 互通）[/h2]
[list]
[*] 本创意工坊包为 [b]纯净 Mod 本体[/b]：不包含任何第三方 QoL Mod（DGSM2 / BetterInfoCards / BiggerCameraZoomOut / Blueprints fixed 均无硬依赖），也不包含任何 .exe / 脚本 / oni-moono 二进制。
[*] [b]无需安装 oni-moono 即可开箱即玩[/b]（原版 Unity Mono 直连可用）；同时完美支持 [b]原版 Mono 与 oni-moono 跨运行时联机互通[/b]。
[*] 如需提升帧率/降低内存或搭建专用服务器，请从 tigin-backwards/oni-moono 官方 GitHub 或创意工坊 3837112063 自行获取 oni-moono v2026.12.04.01，并在 settings.json（UTF-8 无 BOM）中设置 "sandbox": "off" 及以下 8 项 gameTweaks 为 false：off-screen-conveyors、sim-step-pace、low-fps-timing、fast-conduit-sorts、fast-partitioner-events、brain-rate、off-world-fallers、fast-particle-collision。
[/list]

[h2]🌐 联机方式与端口说明[/h2]
[list]
[*] [b]Steam 好友 P2P 直连（房主模式）[/b]：无需端口转发，互加 Steam 好友即可加入大厅。
[*] [b]局域网 / IP / Tailscale 直连[/b]：
    - 房主模式（Listen Host）：默认 [b]UDP 8090[/b]（游戏）+ [b]TCP 8091[/b]（存档传输）
    - 专用服务器模式（向导默认）：默认 [b]UDP 7777[/b]（游戏）+ [b]TCP 7778[/b]（存档传输）；Web 面板默认托管 [b]UDP 7877 / TCP 7878[/b]，保持两端一致即可
    - 可选 Web 控制看板：[b]TCP 18080[/b]（内部桥接 127.0.0.1:18081 严禁映射公网！）
[/list]

[h2]📦 安装与切换提醒[/h2]
[list]
[*] 订阅本条目之前，请先在 Mod 管理器关闭并移走本地开发版（mods/Dev/ONI_Together_dev）或上游原版（3630759126），切勿双开！
[*] 设置与 LAN 身份键保存在 mods/config/ONI_Together/（按程序集名，不随 staticID 变），升级无需迁移；备份或换机请整目录拷贝，不要搬到 ONI_Together_ServerHold/。
[*] 建议联机时关闭已知冲突 Mod：Mod Updater、Build Over Plants、High Pressure Applications。
[/list]

[h2]📜 致谢与协议[/h2]
基于 Lyraedan/Oxygen_Not_Included_Together（Copyright © 2025–2026 Luke Rapkin），遵循 Lyraedan ONI Together License v1.0（Source-Available，非开源协议）。
```

---

## 二、Steam Workshop Description（English · Ready to Paste）

```text
[h1]ONI Together — Server Hold (Shared Universe & Dedicated Server)[/h1]
Enhanced multiplayer fork based on Lyraedan/Oxygen_Not_Included_Together (v0.8.1 / Workshop 3630759126), built for trusted co-op and 7×24h dedicated servers.

[b]staticID: ONI_Together_ServerHold | Protocol: 39 | Minimum Build: 764025 (tested on U60-764961) | APIVersion: 2[/b]
⚠️ All hosts and clients must run the exact same build (Protocol 39) and matching DLCs. Upstream 3630759126 update checks are disabled; settings and the LAN identity key stay in mods/config/ONI_Together/ (named after the assembly, not the staticID), nothing needs migrating. Do NOT enable alongside 3630759126!

[h2]✨ Highlights[/h2]
[list]
[*] [b]Shared Universe (11 layouts, 12–32 worlds / up to 12 homes)[/b]: Claim a home asteroid inside one Spaced Out cluster, with per-world printing pods, per-player research queues & schedules, and cross-planet pod mail.
[*] [b]Dedicated Server Mode[/b]: Zero-disruption Hot-Join, disconnect auto-pause, empty-server freeze, headless oni-moono support, and optional Web Control Panel.
[*] [b]Per-Planet Pause & Live Rollback[/b]: Independent planet clocks/stasis and live in-place single-planet rollback without restarting the server (plus Ctrl+F5 / Ctrl+F9 Quick-SL checkpoints).
[*] [b]Sim-Edge 64-Tick & B0 Client Native Mirror[/b]: Sim-edge cell/conduit/logic deltas, conduit freeze re-phasing, 3-layer vacuum fix, and 1 Hz thermal/DLC1 radiation overlays.
[/list]

[h2]🧩 Pure Mod & Runtime Compatibility[/h2]
[list]
[*] Pure mod package only: zero bundled 3rd-party QoL mods (no hard deps), zero .exe / scripts / oni-moono binaries.
[*] Works out of the box on Vanilla Unity Mono, and supports [b]Vanilla Mono ↔ oni-moono cross-play[/b].
[*] Optional oni-moono v2026.12.04.01 can be obtained directly from tigin-backwards/oni-moono (Workshop 3837112063). Pin settings.json (UTF-8, no BOM) with "sandbox": "off" and these 8 gameTweaks set to false: off-screen-conveyors, sim-step-pace, low-fps-timing, fast-conduit-sorts, fast-partitioner-events, brain-rate, off-world-fallers, fast-particle-collision.
[/list]

[h2]🌐 Ports[/h2]
[list]
[*] Steam P2P (Listen Host): no port forwarding needed.
[*] Listen Host (LAN / Direct IP): UDP 8090 + TCP 8091.
[*] Dedicated Server: UDP 7777 + TCP 7778 (Web Panel default: UDP 7877 + TCP 7878). Optional Web UI: TCP 18080 (NEVER expose internal bridge 127.0.0.1:18081).
[/list]

[h2]📜 License & Credit[/h2]
Upstream: Lyraedan/Oxygen_Not_Included_Together (Copyright © 2025–2026 Luke Rapkin). Governed by Lyraedan ONI Together License v1.0 (source-available, NOT open source).
```

---

## 三、维护者上架检查表（精简版）

完整技术细则请见仓库内 [`tools/release/steam_workshop/WORKSHOP_CHECKLIST.md`](../../tools/release/steam_workshop/WORKSHOP_CHECKLIST.md)。

- [ ] **授权确认**：已取得上游作者 `Lyraedan` 对公开编译包/创意工坊条目的明确书面许可（遵守 [`LICENSE.md`](../../LICENSE.md)）。
- [x] **`staticID` 决策**：已拍板方案 B（`staticID: ONI_Together_ServerHold`、`title: Oxygen Not Included Together (Server Hold)`，`AssemblyName` 保持 `ONI_Together.dll`，已禁用 `Updater.cs` 上游 `3630759126` 检查；设置与 `player_key.txt` 保持在 `mods/config/ONI_Together/`，无需迁移）。
- [x] **路径脱敏重建验收**：`<Deterministic>true</Deterministic>` + `<PathMap>` 已在 clean 构建验收（`ONI_Together.dll` `8,379,904` B，SHA-256 `521db1d4f7db4d5aeb98fc13a47f59c449c51fb7d8a87326b85c05aa64a37f89`，444/444 路径映射 `/src/...`，0 构建机路径，单测 `783/783`，Cecil `AUDIT_ERRORS=0`）。
- [ ] **白名单验收**：仅打包 `ONI_Together.dll`、`mod.yaml`、`mod_info.yaml`、`assets/{linux,mac,windows}/oni_mp_ui_assets`、`translations/{de,pl,zh}.po`、`worldgen/clusters/OniTogetherSharedUniverse*.yaml`（共 20 项）；确认 **0** 个 `.pdb`、`*.pot`、`.exe`、`.bat`、`.ps1`、`oni-moono`、Klei DLL 或第三方 QoL Mod。
- [ ] **封面图检查**：使用原创预制封面 [`docs/assets/workshop-preview.png`](../assets/workshop-preview.png)（`1280×720` PNG，约 455 KB，≤ 1 MB）。
- [ ] **隐藏灰度测试**：先以 `tools/release/steam_workshop/steamcmd_template.vdf` 中的 `"visibility" "2"` 上传隐藏条目，实测订阅、建档、联机、重连及 `mods.json` 切换无误后再切换为公开。
- [ ] **配套说明**：将本页第一、二节文案同步至创意工坊，并在仓库 `README.md` 更新正式工坊链接。

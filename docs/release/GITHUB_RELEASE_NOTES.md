# GitHub Release 发布说明模板：`v0.8.1-p39`（Protocol 39）

> [!CAUTION]
> **维护者发布前必读（合规与构建门禁）**
> 1. **许可证限制（[`LICENSE.md`](../../LICENSE.md)）**：上游 `Lyraedan ONI Together License v1.0` 为 **Source-Available 协议（非开源协议）**，允许公开托管源代码，但 **未经上游作者 `Lyraedan` 明确书面许可，禁止公开上传或分发编译后的二进制安装包**。
> 2. **`oni-moono` 再分发限制**：`oni-moono v2026.12.04.01` 为 `tigin-backwards` 版权所有（`All Rights Reserved`）。**严禁** 将 `*-win-with-moono-local-only.zip` 上传到 GitHub Releases 或其他公共渠道！公开包只能提供纯净 Mod 包 + 自动下载校验官方 `oni-moono` 的脚本。
> 3. **DLL 构建路径脱敏（已完成）**：仓库已配置 `<Deterministic>true</Deterministic>` + `<PathMap>$(MSBuildThisFileDirectory)=/src/</PathMap>`，clean 构建已验证 444/444 条 `[CallerFilePath]` 路径全部重映射为 `/src/...`（0 构建机路径泄漏，`Contains RSDS: False`，核心单测 783/783，Cecil 审计 `AUDIT_ERRORS=0`）；当前公开仓库 [LyVin9527/ONI-Together-ServerHold](https://github.com/LyVin9527/ONI-Together-ServerHold)（分支 `main`）为 **零历史泄漏的纯净源码仓库**（旧开发仓库已转私密）。

---

## 缺氧联机增强版 · ONI Together `v0.8.1-p39`（Protocol 39）

> 基于上游 [Lyraedan/Oxygen_Not_Included_Together](https://github.com/Lyraedan/Oxygen_Not_Included_Together) `v0.8.1` (`450822e0`)；独立 `staticID: ONI_Together_ServerHold`（Option B，`AssemblyName` 保持 `ONI_Together.dll` 兼容存档）。

### ⚠️ 破坏性升级提示（Protocol 39）

- **协议号与包指纹强制锁死**：本版本为 **`Protocol 39`**（含有序格子流、逻辑 Tick 合包、管道冻结头与 `ThermalSyncPacket`）。
- **主机与所有客户端必须同时升级到完全一致的 DLL**，旧版协议（≤ 38）将直接被拒绝加入。
- 升级前建议先对旧存档执行一次手动备份（停服 → 备份 `save_files/` 与 `oni_together_checkpoints/`）。

---

### ✨ 本次版本核心亮点

1. **Sim-Edge P2 深度同步引擎（Slices 1–4）**
   - **有序格子流 (`CellOrderFilter`)**：为 `WorldUpdatePacket`、`CellChunkResyncPacket`、`DigCompletePacket` 引入主机原生帧号、序号与星球世代号，彻底消除旧包覆盖与换星残留。
   - **Sim-Edge 64-Tick & 管道冻结 (`ConduitTickHeader`)**：格子、气液管道、自动化逻辑在原生步边缘同步发送；管道在客户端冻结并按主机节拍重相位；逻辑 Tick 合包大幅降低状态抖动。
   - **B0 客户端原生镜像 (`ClientNativeMirror`)**：客户端冻结本地原生步进，由中央写白名单 + 1 Hz 建筑/物品温度（含腐败/冷藏状态）及 DLC1 辐射补同步流接管。大型存档 3× 倍速实测客户端 **51.3 fps**（对比关闭镜像 14.7 fps）；支持 `synccfg nativemirror=0/1` 在线切换。
   - **三层真空防倒灌与换星硬化 (`7e3eb417`)**：强化换星期间客户端 `KPrefabID` / `ReportErrorDialog` / 广播抑制保护，并清理排空冻结管道残留。
2. **服务器模式与共享宇宙（6–24 星球 / 最大 32 星）**
   - 支持 7×24h 专用服务器、无中断 Hot-Join、掉线自动暂停、无人自动冻结与 64-bit `MonotonicClock`。
   - 内置 11 套共享宇宙星团布局（2–12 母星，12–32 颗星球），含每母星独立打印舱计时、按玩家研究队列、按玩家作息表与跨星打印舱互寄。
   - 支持 **单星独立暂停 / 独立昼夜时钟 / 单星无感热回档（`LiveWorldSwapService`）** 与多人 Quick-SL（`Ctrl+F5` / `Ctrl+F9`）。
3. **独立分支身份 (`ONI_Together_ServerHold`) 与纯净发布**
   - `staticID` 设为 `ONI_Together_ServerHold`，游戏内标题 `Oxygen Not Included Together (Server Hold)`，程序集仍保持 `ONI_Together.dll` 兼容既有存档与 Harmony 引用。
   - 禁用上游创意工坊 `3630759126` 自动更新检查（`Updater.cs`），避免被不兼容包覆盖。
   - 设置与 LAN 身份键保存在 `mods/config/ONI_Together/`（按程序集名，不随 `staticID` 变），升级无需迁移；备份或换机请整目录拷贝，不要搬到 `ONI_Together_ServerHold/`。
   - 仅包含并启用 **`ONI_Together_dev`**，**完全移除** `DGSM2`、`BetterInfoCards`、`BiggerCameraZoomOut`、`Blueprints fixed` 等第三方 Mod 打包/推荐目录（零硬依赖，原版 Mono ↔ `oni-moono` 互通）。
4. **Windows 一键开服/房主脚本 & Web 控制看板**
   - 新增 `一键启动-专用服务器.bat`、`一键启动-房主模式.bat`、`一键更新Mod.bat` 与 `AGENT_INSTALL.md`（AI Agent 一键安装手册）。
   - `tools/web-panel` 提供基于 Node.js 24 的中文工业风实时监控、5 步创世向导、玩家/星球矩阵、日志检索与单星备份回档看板。

---

### 📦 发布产物与校验值（SHA-256）

| 文件名 | 用途 | 可否公开发布 | 大小 / SHA-256 |
| :--- | :--- | :--- | :--- |
| **`ONI_Together-v0.8.1-p39-mod-only.zip`** | **纯净 Mod 包** + Windows 一键脚本 + `AGENT_INSTALL.md` + `README.md` + `SHA256SUMS.txt`（不含 `.pdb` / `*.pot` / Moono / 第三方 Mod） | 获上游书面许可后可公开（已启用 `<PathMap>` 脱敏） | `6,443,573` B（29 项）<br>SHA-256：`9c2e17be359a65f69ded93619b9594712afde1d8dbadbe78c706761215721894` |
| `ONI_Together-v0.8.1-p39-win-with-moono-local-only.zip` | 同上 + 官方未修改 `oni-moono v2026.12.04.01`（仅供本地/私下离线使用） | **严禁公开发布 / 严禁上传 GitHub** | `<仅本地保存，不随 Release 上传>` |
| `ONI_Together-v0.8.1-p39-steam-workshop/` | 创意工坊白名单预备目录（20 个纯净文件） | 见 [`STEAM_WORKSHOP.md`](./STEAM_WORKSHOP.md) | 仅作维护者 staging |

**核心参考校验值（Option B + `<PathMap>` clean 构建）**：
- `ONI_Together.dll`（`8,379,904` B，排除 `.pdb`，0 构建机路径，`444/444` 路径映射为 `/src/...`）：`521db1d4f7db4d5aeb98fc13a47f59c449c51fb7d8a87326b85c05aa64a37f89`
- 官方 `oni-moono-2026.12.04.01-windows-x64.zip`（`45,870,207` B，由脚本从官方 GitHub 自动下载校验）：`d2c064c3e732b876a59b99aca2d285d6539052fbd962bd9ae8621878e9e19a6e`

---

### 🔧 `oni-moono` 与端口提示

- **OniMoono 说明**：脚本引用的 `v2026.12.04.01` 为 `tigin-backwards/oni-moono` **官方未修改原版**（SHA-256 306/306 校验通过）。不装 Moono 也可直接用原版 Unity Mono 运行，且 **Mono ↔ Moono 跨运行时互通**。使用 Moono 时脚本自动写入 UTF-8 无 BOM 的 `settings.json`（`"sandbox": "off"` + 8 项 `gameTweaks: false`）。
- **端口对照**：
  - 专用服务器（向导默认）：**UDP `7777` + TCP `7778`**（Web 面板托管默认 **`UDP 7877` + TCP `7878`**，部署时保持一致即可）
  - 房主模式（Listen Host）：**UDP `8090` + TCP `8091`**
  - Steamworks P2P：免端口转发
  - Web 控制面板（可选）：**TCP `18080`**（内部桥接 `127.0.0.1:18081` **严禁映射公网**）

---

### English Summary

**ONI Together `v0.8.1-p39` (Protocol 39, Option B `staticID: ONI_Together_ServerHold`)** — clean source-only public repo export at [LyVin9527/ONI-Together-ServerHold](https://github.com/LyVin9527/ONI-Together-ServerHold) (`main`), based on upstream [Lyraedan/Oxygen_Not_Included_Together](https://github.com/Lyraedan/Oxygen_Not_Included_Together) `v0.8.1`.

- **Breaking protocol & independent identity**: All peers must update to **Protocol 39** simultaneously. `staticID` is now `ONI_Together_ServerHold` (`AssemblyName` stays `ONI_Together.dll` for save compatibility), upstream `3630759126` auto-update check is disabled, and settings plus the LAN identity key stay in `mods/config/ONI_Together/` (named after the assembly, not the `staticID`) — nothing needs migrating.
- **Key features**: Dedicated Server Mode with 64-bit `MonotonicClock`, Shared Universe (11 layouts, 2–12 homes / 12–32 worlds), per-planet independent pause & live in-place rollback, Sim-Edge 64-tick sync, B0 Client Native Mirror (`51.3 fps` vs `14.7 fps` at 3× on large save), and Node.js 24 Web Control Panel.
- **Pure mod & Moono**: Zero bundled 3rd-party QoL mods (no hard deps), zero `.pdb`/`.pot`, `<Deterministic>` + `<PathMap>` path-scrubbed DLL. Optional `oni-moono v2026.12.04.01` is the unmodified official release downloaded at setup time and SHA-256 verified (Vanilla Mono ↔ Moono cross-play supported).
- **Compliance reminders**: Subject to [Lyraedan ONI Together License v1.0](../../LICENSE.md) (source-available; written permission required before distributing compiled fork binaries). Never publicly upload `oni-moono` (`All Rights Reserved`) or `*-local-only.zip`.
- **Assets**: `ONI_Together-v0.8.1-p39-mod-only.zip` (`6,443,573` B, SHA-256 `9c2e17be359a65f69ded93619b9594712afde1d8dbadbe78c706761215721894`; clean DLL `521db1d4f7db4d5aeb98fc13a47f59c449c51fb7d8a87326b85c05aa64a37f89`).

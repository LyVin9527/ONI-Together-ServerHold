# ONI Together Windows 开服、组网与运维指南（Protocol 39）

> 适用范围：Windows x64 房主模式（Listen Host）与 7×24h 专用服务器（Dedicated Server）。
> 如果你想让 **豆包 / ChatGPT / Claude / Cursor** 帮你自动装好并校验，请直接打开同目录的 **[AGENT_INSTALL.md](./AGENT_INSTALL.md)**。
> 回到仓库主页请看 [README.md](../../README.md) · 协议与分发限制请看 [LICENSE.md](../../LICENSE.md)。

---

## 一、专用服务器 vs 房主模式怎么选？

| 对比维度 | 房主模式（Listen Host） | 专用服务器模式（Dedicated Server） |
| :--- | :--- | :--- |
| **启动入口** | `一键启动-房主模式.bat`（`start_host_listen.ps1`） | `一键启动-专用服务器.bat`（`start_dedicated_server_wizard.ps1`） |
| **适用场景** | 约时间一起玩、房主自己也要边玩边开 | 亲友 7×24h 随时上线、无人时自动暂停冻结 |
| **主机角色** | 房主拥有起始母星（w0）并正常游玩 | 主机不占母星；起始母星留给第一个认领的玩家 |
| **默认端口** | **UDP `8090`** + **TCP `8091`**（Steam P2P 免转发） | **UDP `7777`** + **TCP `7778`**（Web 面板托管默认 **`7877`/`7878`**） |
| **是否需要独立存档目录** | 复用普通游戏目录 | **必须独立目录**（默认 `%LOCALAPPDATA%\ONI_Together_DedicatedServer`） |
| **推荐运行时** | 原版 Mono 或 `oni-moono`（**两者互通**） | 推荐官方 `oni-moono v2026.12.04.01`（`--headless` + 低内存 GC） |
| **监控与运维** | 游戏内 `Shift+F3` 同步监控 HUD、`Ctrl+F5`/`Ctrl+F9` 快存回档 | 控制台优雅 `/save` + `/stop` 看门狗 + 可选 Web 控制看板（`18080`） |
| **第三方 QoL Mod** | **默认纯净不捆绑**（零硬依赖） | **默认纯净不捆绑**（零硬依赖） |

---

## 二、快速启动命令速查

### 1. 房主模式（`start_host_listen.ps1`）

```powershell
# 交互菜单（双击 一键启动-房主模式.bat 等价）
.\start_host_listen.ps1

# 首次安装 + 防火墙（默认自动下载并校验官方 oni-moono v2026.12.04.01）
.\start_host_listen.ps1 -Mode setup -Port 8090 -ConfigureFirewall

# 不使用 Moono（纯原版 Unity Mono，一样可以和用 Moono 的朋友联机）
.\start_host_listen.ps1 -Mode setup -Port 8090 -NoMoono -ConfigureFirewall

# 启动游戏 / 仅更新 Mod / 检查状态 / 还原 mods.json
.\start_host_listen.ps1 -Mode launch
.\start_host_listen.ps1 -Mode update       # 等价于双击 一键更新Mod.bat
.\start_host_listen.ps1 -Mode status
.\start_host_listen.ps1 -Mode restore
```

常用开关：`-GameDir <路径>`、`-MoonoZip <离线包路径>`、`-OnlyThisMod`（强制只启用本 Mod）、`-RemoveMoono`、`-Force`。

### 2. 专用服务器模式（`start_dedicated_server_wizard.ps1`）

```powershell
# 交互向导（双击 一键启动-专用服务器.bat 等价）
.\start_dedicated_server_wizard.ps1

# 首次初始化 + 新建 6 母星共享宇宙 + 防火墙 + 本机 Web 面板（127.0.0.1:18080）
.\start_dedicated_server_wizard.ps1 -Mode setup -AutoNew -Homes 6 -Port 7777 -ConfigureFirewall -WithWebPanel

# 允许局域网/Tailscale 访问 Web 面板（绑定 0.0.0.0:18080 并放行 TCP 18080）
.\start_dedicated_server_wizard.ps1 -Mode setup -AutoNew -Homes 6 -Port 7777 -ConfigureFirewall -WithWebPanel -LanWebPanel

# 启动 / 状态 / 优雅停服（自动发送 /save + /stop）/ 更新 Mod / 仅装 Moono
.\start_dedicated_server_wizard.ps1 -Mode start -Port 7777
.\start_dedicated_server_wizard.ps1 -Mode status
.\start_dedicated_server_wizard.ps1 -Mode stop
.\start_dedicated_server_wizard.ps1 -Mode update
.\start_dedicated_server_wizard.ps1 -Mode install-moono
```

全部参数说明：`-GameDir`、`-ServerDir`、`-SaveName`、`-Port`（默认 `7777`）、`-MaxPlayers`（默认 `8`）、`-ServerName`、`-Password`、`-NoMoono`、`-MoonoZip`、`-WithWebPanel`、`-LanWebPanel`、`-AutoNew`、`-Homes 2|3|4|5|6|8|12`（默认 `6`）、`-Seed`、`-ClusterId`、`-ConfigureFirewall`、`-CreateShortcut`、`-Force`、`-ModSource`、`-StopGraceSec`（默认 `45`）、`-NoWatchdog`、`-GcMode`（默认 `low-memory`）。

> **关于官方 `oni-moono v2026.12.04.01` 的运行说明**：
> - 脚本从 `tigin-backwards/oni-moono` 官方 GitHub Release 下载并验证 SHA-256（`d2c064c3e732b876a59b99aca2d285d6539052fbd962bd9ae8621878e9e19a6e`），**不重新分发**该二进制。
> - 官方发行包不含本仓库私有研究分支的 `--dedicated-server` 扩展运行时，启动器会自动检测并用官方 `--headless --run-home ...` + `ONI_TOGETHER_DEDICATED=1` / `ONI_MOONO_DEDICATED=1` / `ONI_DEDICATED_RUN_HOME` 启动，`MoonoDedicatedBridge` 自动平滑降级。
> - 联机时 `settings.json`（UTF-8 无 BOM）会自动保留原有设置并写入 `"sandbox": "off"` 与 8 项 `gameTweaks: false`。

---

## 三、组网与路由器端口转发方案

| 组网方案 | 适合人群 | 需要映射端口吗？ | 延迟与稳定性 | 操作要点 |
| :--- | :--- | :--- | :--- | :--- |
| **方案 1：Steam P2P（房主模式）** | 2–4 人熟人偶尔联机 | **不需要** | 取决于 Steam 中继质量 | 主机与好友互加 Steam 好友，主菜单「联机」创建 Steam 大厅；注意专用服若用 Steam 需独立拥有游戏的账号 |
| **方案 2：Tailscale / ZeroTier（最推荐）** | 无公网 IPv4、长期亲友服 | **不需要路由器转发**（只需放行本机防火墙） | 直连打洞成功率高，低延迟且自带加密 | 所有玩家登录同一虚拟局域网，输入主机虚拟 IP（示例 `100.64.0.5`）和端口（专服 `7777` / `7877`，房主 `8090`） |
| **方案 3：局域网 (LAN)** | 同一路由器/宿舍/家庭 | 只需放行主机防火墙 | 极低延迟（< 2 ms） | 朋友输入主机局域网 IP（示例 `192.168.1.100`）和对应端口 |
| **方案 4：公网 IPv4 + 路由器端口转发** | 有公网 IP 或固定域名的服务器 | **需要同时转发 UDP 与 TCP** | 取决于公网带宽与上行 | 路由器把外网 **UDP `port`** 与 **TCP `port+1`** 同时转发到主机内网 IP（例如 `7777/UDP + 7778/TCP` 或 `8090/UDP + 8091/TCP`） |

> **切记两个端口必须成对放行！** 漏掉 `TCP (port + 1)` 会导致能看到服务器却卡在下载存档超时。

### 端口对照速查（避免混淆）

- 启动向导 `start_dedicated_server_wizard.ps1`（及 C# `DedicatedServerConfigData.DefaultPort`）：**`UDP 7777` / `TCP 7778`**
- Web 控制台 `tools/web-panel`（`config.ts` 默认 `gamePort`）：**`UDP 7877` / `TCP 7878`**（两者任选其一，确保主机、面板配置与玩家填写一致）
- 房主模式 `start_host_listen.ps1`（及 `LanSettings.Port`）：**`UDP 8090` / `TCP 8091`**
- 可选 Web 控制看板：**`TCP 18080`**
- 内部桥接 Bridge：**`127.0.0.1:18081`**（**绝对不要**在防火墙放行或在路由器映射！）

---

## 四、Web 控制看板安全最佳实践

`tools/web-panel` 提供单端口（默认 `18080`）的中文工业风监控与管理界面，使用前请落实以下 5 条安全规范：

1. **默认仅本机监听**：不加 `-LanWebPanel` 时只绑定 `127.0.0.1:18080`，可通过 SSH 端口转发或 Tailscale Serve 安全访问。
2. **公网/局域网暴露前必改强密码**：首次启动会生成强随机管理员密码并写入 `<DATA_DIR>\initial_password.txt`（也可通过环境变量 `PANEL_ADMIN_PASSWORD` 指定），登录后请妥善保管并及时删除明文初始文件。
3. **严禁暴露 `127.0.0.1:18081`**：这是游戏引擎与同机面板之间的私有桥接端口，没有任何面向公网的设计，必须保持回环监听。
4. **公网使用请套 HTTPS 反向代理**：如确需域名访问（示例 `https://panel.example.com`），请通过 Caddy / Nginx 配置 TLS 证书并支持 WebSocket（`/ws`）转发，同时开启面板登录限流。
5. **配置文件编码**：手改 `dedicated_server.json`、`panel_config.json` 或 `settings.json` 时必须保存为 **UTF-8 无 BOM**（推荐用 VS Code 或 Notepad++ 检查右下角编码）。

---

## 五、存档备份、多人 Quick-SL 与单星独立热回档

### 1. 自动与手动检查点（Quick-SL）
- 仅主机执行定期自动存点（默认**暂停时不计时**，保存在存档目录下的 `oni_together_checkpoints/`，不会覆盖主存档）。
- 游戏内快捷键（避开 F1–F11 概览键）：
  - **`Ctrl + F5`**：立即手动存点；
  - **`Ctrl + F9`**：打开检查点列表（点击回档前自动先留一份 `[回档前]` 备份）。

### 2. 单星独立热回档（Protocol 37+ / 39）
- 在共享宇宙中，当某位玩家的母星发生事故（如高温泄漏、真空破裂）时，无需全服停机重载：
  - 通过单星回档接口或 Web 看板「备份与回档」标签发起单星回档；
  - 主机与所有在线客户端通过 `LiveWorldSwapService` 在线替换目标星球的数据与状态，**其他星球上的玩家不会被打断**（极端情况会自动安全回退到全服重载）。
- **日常停服备份习惯**：
  1. 先执行 `.\start_dedicated_server_wizard.ps1 -Mode stop`（或在控制台发送 `/save` → `/stop`）；
  2. 等待进程彻底退出、`server_status.json` 状态变为 `stopped`；
  3. 备份整个 `<ServerDir>\save_files\` 目录（以及 `oni_together_checkpoints/` 和 `dedicated_server.json`）。

---

## 六、共享宇宙 DLC 需求速查

| 布局 | 总星球数 | 可认领母星数 | 所需 DLC |
| :--- | :--- | :--- | :--- |
| 2–3 母星小宇宙 | 12–13 颗 | 2–3 颗 | 眼冒金星 (`Spaced Out!`) |
| 4 母星小宇宙 | 14 颗 | 4 颗 | 眼冒金星 + 史前星球包 |
| 5 母星小宇宙 | 15 颗 | 5 颗 | 眼冒金星 + 史前 + 水生星球包 |
| **标准 6 母星（推荐）** | **16 颗** | **6 颗** | 眼冒金星 + 冰霜 + 史前 + 水生星球包 |
| **8 母星经典大星** | **24 颗** | **8 颗** | 眼冒金星 + 冰霜 + 史前 + 水生星球包 |
| **大型 12 母星** | **32 颗** | **12 颗** | 眼冒金星 + 冰霜 + 史前 + 水生星球包（建议主机 ≥ 32 GB 内存） |

> 所有客户端与主机必须启用**完全一致的 DLC**；房主模式选「小卫星 / 经典大星 / 混合」均可在游戏内「新建共享宇宙」弹窗直接切换。

---

## 七、常见报错自愈表

| 现象 / 报错 | 最常见原因 | 解决方案 |
| :--- | :--- | :--- |
| 加入时提示「协议版本不符 / PacketFingerprint 不匹配」 | 主客 `ONI_Together.dll` 不是同一次构建 | 所有人关闭游戏，运行 `一键更新Mod.bat`，核对 `SHA256SUMS.txt` |
| 连不上服务器 / 超时 | 防火墙拦了 UDP 端口，或 Tailscale 离线 | 执行 `-ConfigureFirewall`；确认双方 `ping` 通；确认端口一致（`7777` vs `7877` vs `8090`） |
| 能连上但卡在「下载存档」 | 漏放行了 **TCP `port + 1`** | 防火墙与路由器同时放行 `TCP 7778`（或 `7878` / `8091`） |
| `OniMoono.exe` 启动卡死 90 秒 | 直接双击未传 `-- "<GameDir>\OxygenNotIncluded.exe"` | 改用 `一键启动-房主模式.bat` 启动，或 Steam 启动项加 `"<moonoExe>" -- %command%` |
| JSON 读取报 `Unexpected token` / `Invalid character` | 文件带了 **UTF-8 BOM** | 用启动器重写，或用 VS Code 选择「通过编码保存 → UTF-8（无 BOM）」 |
| 「创建并开服」变灰 | 缺少对应布局需要的 DLC | 启用缺失 DLC 并重启，或将母星数减少到已拥有 DLC 的档位 |
| 游戏内 Mod 列表同时启用了本分支与上游原版 `3630759126` | 虽已采用独立 `staticID: ONI_Together_ServerHold`，但两者的 Harmony Patch 会互斥 | 禁用上游原版，仅保留 `Oxygen Not Included Together (Server Hold)`（旧 `mods/config/ONI_Together/player_key.txt` 会自动迁移至 `ONI_Together_ServerHold/`） |
| 专用服务器拒绝启动并报错路径不安全 | `-ServerDir` 指向了个人 `Documents\Klei\OxygenNotIncluded` | 改用独立目录，如 `C:\DedicatedServer\ONI` 或默认的 `%LOCALAPPDATA%\ONI_Together_DedicatedServer` |
| 同一 Steam 账号两台电脑互踢 | 专用服和玩家电脑登了同一个 Steam 账号 | 直连/IP 模式不依赖 Steam 大厅，把专用服那台的 Steam 切到**离线模式**即可 |
| 客户端 3× 倍速画面仍偏卡 | 确认是否关闭了原生镜像，或主机自身帧率不足 | 聊天/控制台检查 `synccfg` 中 `nativemirror` 是否开启；按 `Shift+F3` 排查主机 `Sim200ms` 耗时 |

> 仍无法解决时，请打包 `%USERPROFILE%\AppData\LocalLow\Klei\Oxygen Not Included\Player.log`（或专服 `<ServerDir>\logs\`）脱敏后提交反馈。

# AI Agent 一键安装与启动执行手册（ONI Together · Protocol 39）

> 专为 **豆包 / ChatGPT / Claude / Cursor / Windsurf / Antigravity** 等 AI 助手编写的 **确定性 Windows 执行手册**。
> 请严格按顺序执行每一步并核对校验值，**禁止猜测路径、禁止跳过 SHA-256 校验、禁止写入 UTF-8 BOM、禁止修改用户存档或无关配置**。

---

## 一、给用户的「直接复制发给 AI」提示词

把下面整段话复制发给你的 AI 助手即可（把 `<解压目录>` 替换为你实际解压发布包的位置，例如 `C:\Games\ONI_Together`）：

```text
请严格按照 <解压目录>\AGENT_INSTALL.md（或仓库 docs/release/AGENT_INSTALL.md）的确定性步骤，在这台 Windows 电脑上为我安装并配置 ONI Together（Protocol 39）。

执行要求：
1. 先探测《缺氧》Steam 安装目录，并检查是否有 OxygenNotIncluded.exe 或 OniMoono.exe 正在运行（如有请先停下来提醒我关闭）。
2. 只安装并启用纯净的 ONI_Together_dev（校验 ONI_Together.dll 的 SHA-256），不要安装或启用任何第三方 QoL Mod（DGSM2 / BetterInfoCards / BiggerCameraZoomOut / Blueprints fixed 均不需要）。
3. 询问我是否需要安装可选的官方原版 oni-moono v2026.12.04.01（不装也能玩，原版 Mono 与 Moono 可互通）；若安装，必须从官方 Release 下载或使用我提供的离线 zip，并校验 SHA-256，同时以 UTF-8 无 BOM 合并写入 8 项联机安全 gameTweaks=false 与 "sandbox":"off"，保留我原有的其他 settings.json 键。
4. 询问我要选哪一种模式：
   - A. 房主模式 / 客户端游玩（Listen Host，默认 UDP 8090 / TCP 8091）
   - B. 专用服务器模式（默认 UDP 7777 / TCP 7778，可选本机 Web 控制看板 TCP 18080）
5. 按文档中的精确 PowerShell 命令执行，不要把个人 Documents\Klei\OxygenNotIncluded 当作专服 ServerDir，不要开放 127.0.0.1:18081 到防火墙。
6. 完成后向我汇报：游戏目录、Mod DLL SHA-256 校验结果、Moono/settings.json 状态、防火墙规则、以及启动命令和回滚方法。
```

---

## 二、固定基线与校验清单（严禁幻觉）

| 项目 | 精确值 |
| :--- | :--- |
| Mod 磁盘目录名 | `ONI_Together_dev`（位于 `<Documents>\Klei\OxygenNotIncluded\mods\Dev\ONI_Together_dev`） |
| `staticID` / 游戏内标题 | `ONI_Together_ServerHold` / `Oxygen Not Included Together (Server Hold)`（`ONI_Together.dll` 文件名不变，自动迁移旧版 `mods/config/ONI_Together/player_key.txt`，已禁用上游 `3630759126` 更新检查） |
| 协议版本 / 基线 | `Protocol 39` / Option B 独立身份 + `<PathMap>`（`version: 0.8.1-alpha`，`minimumSupportedBuild: 764025`，实测 U60-764961） |
| `ONI_Together.dll` 大小 | `8,379,904` 字节（已通过 `<PathMap>` 脱敏，444/444 路径映射至 `/src/...`，0 构建机路径） |
| `ONI_Together.dll` SHA-256 | `521db1d4f7db4d5aeb98fc13a47f59c449c51fb7d8a87326b85c05aa64a37f89` |
| 可选 `oni-moono` 官方版本 | `v2026.12.04.01`（官方未修改，All Rights Reserved，**不随公开发布包重传**） |
| `oni-moono` 官方下载地址 | `https://github.com/tigin-backwards/oni-moono/releases/download/v2026.12.04.01/oni-moono-2026.12.04.01-windows-x64.zip` |
| `oni-moono` zip 大小 / SHA-256 | `45,870,207` 字节 / `d2c064c3e732b876a59b99aca2d285d6539052fbd962bd9ae8621878e9e19a6e` |
| 第三方 QoL Mod | **0 个**（纯净安装，严禁额外下载/开启 DGSM2、BetterInfoCards、BiggerCameraZoomOut、Blueprints fixed） |
| JSON 编码要求 | **UTF-8 无 BOM**（严禁使用 PowerShell 5.1 默认 `Set-Content -Encoding UTF8` 直接覆盖 JSON，因会写入 BOM 导致解析报错！） |
| 禁止暴露端口 | **`127.0.0.1:18081`**（DedicatedWebBridge 内部回环桥接，严禁加入防火墙或公网映射） |

---

## 三、AI Agent 分步执行清单

> **最推荐路径**：若当前目录包含本项目的官方启动脚本（`start_host_listen.ps1` 与 `start_dedicated_server_wizard.ps1`），**优先直接调用它们**——脚本内部已封装自动探测、备份、UTF-8 无 BOM 写入、SHA-256 校验、防火墙配置与启动参数。下文同时给出每一步的核对命令，便于 Agent 逐步验证或排障。

### 步骤 1：探测《缺氧》安装目录与运行进程

```powershell
# 1) 检查进程：若非空，必须先提醒用户保存并关闭游戏/服务器！
Get-Process -Name "OxygenNotIncluded", "OniMoono" -ErrorAction SilentlyContinue | Select-Object Name, Id, Path

# 2) 探测 Steam 安装路径（优先查注册表，再查常见盘符）
$steamPath = (Get-ItemProperty -Path "HKCU:\Software\Valve\Steam" -ErrorAction SilentlyContinue).SteamPath
$gameCandidates = @()
if ($steamPath) {
    $gameCandidates += (Join-Path $steamPath "steamapps\common\OxygenNotIncluded")
    $vdf = Join-Path $steamPath "steamapps\libraryfolders.vdf"
    if (Test-Path -LiteralPath $vdf) {
        Select-String -Path $vdf -Pattern '"path"\s+"([^"]+)"' | ForEach-Object {
            $lib = $_.Matches[0].Groups[1].Value -replace '\\\\','\'
            $gameCandidates += (Join-Path $lib "steamapps\common\OxygenNotIncluded")
        }
    }
}
foreach ($d in @("C","D","E","F","G")) {
    $gameCandidates += "${d}:\SteamLibrary\steamapps\common\OxygenNotIncluded"
    $gameCandidates += "${d}:\Program Files (x86)\Steam\steamapps\common\OxygenNotIncluded"
}
$gameDir = $gameCandidates | Where-Object { Test-Path -LiteralPath (Join-Path $_ "OxygenNotIncluded.exe") } | Select-Object -First 1
Write-Host "DETECTED_GAME_DIR=$gameDir"
```

**预期输出**：`DETECTED_GAME_DIR=<含 OxygenNotIncluded.exe 的有效目录>`。若为空，停止并询问用户提供实际目录。

### 步骤 2：确认目标为纯净 `ONI_Together_dev` 并校验 DLL SHA-256

在发布包解压目录执行：

```powershell
$dllPath = Join-Path (Get-Location) "ONI_Together_dev\ONI_Together.dll"
$expected = "521db1d4f7db4d5aeb98fc13a47f59c449c51fb7d8a87326b85c05aa64a37f89"
$actual = (Get-FileHash -LiteralPath $dllPath -Algorithm SHA256).Hash.ToLower()
if ($actual -ne $expected) { throw "DLL SHA-256 不匹配! actual=$actual expected=$expected" }
Write-Host "DLL_OK=$actual"
```

同时检查 `ONI_Together_dev\` 内**不应存在** `.pdb`、`*.pot`、`Assembly-CSharp.dll` 或任何第三方 Mod 文件。

### 步骤 3（可选）：安装官方未修改 `oni-moono v2026.12.04.01` 与 MP 安全配置

> 不安装 `oni-moono` 也可以直接用原版 Unity Mono 游玩，且 **Mono ↔ Moono 完全互通**。若用户选择跳过，直接给步骤 4/5 加上 `-NoMoono`。

- **若由脚本自动下载并校验（推荐）**：`start_host_listen.ps1` / `start_dedicated_server_wizard.ps1` 均会自动从官方 GitHub Release 下载并验证 SHA-256（若用户已有本地离线包，可传 `-MoonoZip "<zip路径>"`）。
- **如需手工校验离线包哈希**：
  ```powershell
  (Get-FileHash -LiteralPath "<moono.zip>" -Algorithm SHA256).Hash.ToLower()
  # 必须严格等于: d2c064c3e732b876a59b99aca2d285d6539052fbd962bd9ae8621878e9e19a6e
  ```
- **MP 安全 `settings.json` 锁定项（UTF-8 无 BOM，合并而非整文件覆盖！）**：
  在保留用户其他原有字段的前提下，必须写入：
  - 顶层：`"sandbox": "off"`（保持 Mod 文件 I/O 与局域网联机网络可用）
  - `gameTweaks` 对象内以下 **8 个键全部为 `false`**：
    1. `"off-screen-conveyors": false`（避免与实体对账冲突）
    2. `"sim-step-pace": false`（避免客户端时钟漂移）
    3. `"low-fps-timing": false`（避免低帧率下客户端时钟漂移）
    4. `"fast-conduit-sorts": false`
    5. `"fast-partitioner-events": false`
    6. `"brain-rate": false`
    7. `"off-world-fallers": false`
    8. `"fast-particle-collision": false`

  > 脚本写入完成后，Agent 可用如下只读命令复核（确认无 UTF-8 BOM `EF BB BF` 且 9 个键值正确）：
  > ```powershell
  > $cfg = "<OniMoono所在目录>\settings.json"
  > $bytes = [System.IO.File]::ReadAllBytes($cfg)
  > $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
  > Write-Host "HAS_BOM=$hasBom"
  > $json = [System.IO.File]::ReadAllText($cfg, (New-Object System.Text.UTF8Encoding($false))) | ConvertFrom-Json
  > Write-Host "SANDBOX=$($json.sandbox)"
  > $json.gameTweaks | ConvertTo-Json
  > ```
  > **预期**：`HAS_BOM=False`、`SANDBOX=off`、上述 8 个键全为 `false`。

### 步骤 4：按用户选择执行安装与防火墙配置

#### 分支 A：普通玩家 / 房主模式（Listen Host，默认 `UDP 8090` / `TCP 8091`）

```powershell
# 推荐：安装/校验纯净 ONI_Together_dev + 官方 Moono + 放行防火墙（默认保留其他非冲突 Mod）
powershell -NoProfile -ExecutionPolicy Bypass -File .\start_host_listen.ps1 -Mode setup -GameDir "$gameDir" -Port 8090 -ConfigureFirewall

# 若用户不要 Moono（使用原版 Unity Mono）：
powershell -NoProfile -ExecutionPolicy Bypass -File .\start_host_listen.ps1 -Mode setup -GameDir "$gameDir" -Port 8090 -NoMoono -ConfigureFirewall

# 若用户有本地离线 Moono zip：
powershell -NoProfile -ExecutionPolicy Bypass -File .\start_host_listen.ps1 -Mode setup -GameDir "$gameDir" -Port 8090 -MoonoZip "<moono.zip路径>" -ConfigureFirewall
```

可选附加开关：`-OnlyThisMod`（强制只启用本 Mod）、`-RemoveMoono`（清理旧 Moono）、`-Force`（覆盖校验）。

> **重要检查**：若脚本输出警告发现上游旧版 `ONI_Together`（例如订阅了上游创意工坊 `3630759126`）或冲突 Mod（如 `Mod Updater` `2018291283`），请提醒用户在游戏 Mod 列表中禁用冲突项。旧版 `mods/config/ONI_Together/player_key.txt` 会在首次启动时自动复制迁移到 `mods/config/ONI_Together_ServerHold/player_key.txt`，保留原母星认领身份。

#### 分支 B：专用服务器模式（Dedicated Server，默认 `UDP 7777` / `TCP 7778`）

> **安全红线**：`-ServerDir` 默认为 `%LOCALAPPDATA%\ONI_Together_DedicatedServer`，脚本会拒绝指向个人 `Documents\Klei\OxygenNotIncluded`。请勿把个人存档目录用作专服目录！

```powershell
# 首次部署并新建 6 母星共享宇宙 + 防火墙（默认不开放公网 Web 面板，加 -WithWebPanel 仅绑定 127.0.0.1:18080）
powershell -NoProfile -ExecutionPolicy Bypass -File .\start_dedicated_server_wizard.ps1 `
    -Mode setup -GameDir "$gameDir" -Port 7777 -AutoNew -Homes 6 -ConfigureFirewall -WithWebPanel

# 若需局域网/Tailscale 访问 Web 看板，追加 -LanWebPanel（同时会放行 TCP 18080；切勿放行 18081！）
# 若不使用 Moono，追加 -NoMoono
# 若使用本地离线 Moono zip，追加 -MoonoZip "<moono.zip路径>"
```

注意：`start_dedicated_server_wizard.ps1` 默认使用 **`UDP 7777` / `TCP 7778`**；如果你随后改用 `tools/web-panel` 托管（默认 `gamePort = 7877`），请在 Web 面板设置或 `-Port` 中把两者统一。

### 步骤 5：启动与健康校验

#### 分支 A（房主模式 / 客户端）

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\start_host_listen.ps1 -Mode launch -GameDir "$gameDir"
powershell -NoProfile -ExecutionPolicy Bypass -File .\start_host_listen.ps1 -Mode status
```

- **重要防卡顿机制**：使用 `oni-moono` 时，`launch` 会自动设置 `$env:SteamAppId='457140'` 并以 `-- "<GameDir>\OxygenNotIncluded.exe"` 调用 `OniMoono.exe`，避免卡在 `SteamClient` 约 90 秒。
- 如果用户习惯从 Steam 点「开始游戏」，把脚本打印的 `"<moonoExe>" -- %command%` 粘贴到 Steam 游戏属性 → 启动选项即可。
- **预期结果**：游戏正常弹出主菜单 → 「模组」列表中 `Oxygen Not Included Together (Server Hold)` 处于勾选启用状态（无红框报错），主菜单出现「联机」按钮。

#### 分支 B（专用服务器）

```powershell
# 日常启动（默认带看门狗自动重启；Ctrl+C 会自动发送 /save + /stop）
powershell -NoProfile -ExecutionPolicy Bypass -File .\start_dedicated_server_wizard.ps1 -Mode start -Port 7777

# 另开终端检查状态与防火墙规则
powershell -NoProfile -ExecutionPolicy Bypass -File .\start_dedicated_server_wizard.ps1 -Mode status
Get-NetFirewallRule -DisplayName "*ONI*" -ErrorAction SilentlyContinue | Select-Object DisplayName, Enabled, Direction, Action
```

- **预期结果**：
  - `server_status.json` 持续刷新心跳，且监听 `UDP 7777`、`TCP 7778`（以及按需 `127.0.0.1:18080` / `0.0.0.0:18080`）；
  - 官方原版 `oni-moono v2026.12.04.01` 自动以 `--headless --run-home ...` + `ONI_TOGETHER_DEDICATED=1` / `ONI_MOONO_DEDICATED=1` / `ONI_DEDICATED_RUN_HOME` 启动（无需 `--dedicated-server` 参数）；
  - **优雅停服命令**：`.\start_dedicated_server_wizard.ps1 -Mode stop`（等待最多 `-StopGraceSec 45` 秒保存后退出）。

### 步骤 6：检查 `mods.json` 无 BOM & 无重复启用

```powershell
$modsJson = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "Klei\OxygenNotIncluded\mods\mods.json"
if (Test-Path -LiteralPath $modsJson) {
    $b = [System.IO.File]::ReadAllBytes($modsJson)
    Write-Host "MODS_JSON_HAS_BOM=$($b.Length -ge 3 -and $b[0] -eq 0xEF -and $b[1] -eq 0xBB -and $b[2] -eq 0xBF)"
    $m = [System.IO.File]::ReadAllText($modsJson, (New-Object System.Text.UTF8Encoding($false))) | ConvertFrom-Json
    $m.mods | Where-Object { $_.enabled -eq $true } | Select-Object @{n='id';e={$_.label.id}}, @{n='title';e={$_.label.title}}, @{n='platform';e={$_.label.distribution_platform}}
}
```

**预期**：`MODS_JSON_HAS_BOM=False`，启用列表中仅有一份 `ONI_Together_dev`（`platform=4`），无重复的 `3630759126`。

---

## 四、一键更新与回滚方法

- **更新 Mod**（所有玩家保持 Protocol 39 完全一致）：
  - 双击 `一键更新Mod.bat`，或运行 `.\start_host_listen.ps1 -Mode update`（专用服也支持 `.\start_dedicated_server_wizard.ps1 -Mode update`）。
- **房主模式一键还原安装前的 `mods.json`**：
  ```powershell
  .\start_host_listen.ps1 -Mode restore
  ```
- **专用服务器紧急停服**：先执行 `.\start_dedicated_server_wizard.ps1 -Mode stop`；如需卸载，只需删掉你自定义的 `-ServerDir` 即可，个人存档目录不受任何影响。
- **排障日志位置**：
  - 房主 / 客户端：`%USERPROFILE%\AppData\LocalLow\Klei\Oxygen Not Included\Player.log`
  - 专用服务器：`<ServerDir>\logs\`（以及 `<ServerDir>\server_status.json`）

---

## 五、Agent 完成汇报模板

全部校验通过后，请按下面结构回复用户（严禁泄露用户真实公网 IP / 密码 / token）：

- 游戏目录：`<path>`
- 运行时：`Vanilla Unity Mono` / `OniMoono v2026.12.04.01 (SHA-256 OK, 8 gameTweaks=false, sandbox=off, BOM=False)`
- Mod 状态：`ONI_Together_dev`（`Protocol 39`，DLL SHA-256 `OK`），`mods.json` BOM=`False`，无第三方 QoL Mod 捆绑
- 运行模式与端口：`房主模式 (UDP 8090 / TCP 8091)` 或 `专用服务器 (UDP 7777 / TCP 7778)`（`127.0.0.1:18081` 未暴露）
- 下一步操作与回滚命令：`<给用户 2 行可复制命令>`

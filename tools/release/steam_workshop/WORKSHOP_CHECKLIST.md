# Steam 创意工坊上架与适配检查清单（`Oxygen Not Included` / AppID `457140`）

> 本文档为 **独立 Steam 创意工坊上架前的合规与技术筹备清单**。当前分支已完成 **Option B 独立身份切换（`staticID: ONI_Together_ServerHold`）**、上游 `Updater` 绕过、`player_key.txt` 自动迁移及 `<PathMap>` / `<Deterministic>` 编译脱敏配置，**尚未上传任何工坊条目或分发受限二进制**。

---

## 1. 法律与授权合规红线（上传前必须首先确认）

1. **上游仓库许可证（`LICENSE.md` — Lyraedan ONI Together License v1.0）**
   - 该协议是**源代码公开的非开源协议（custom source-available license, NOT an Open Source license）**。
   - **允许**：公开托管源代码、Fork 仓库及源码修改版（前提是不提供编译后的二进制/安装包）。
   - **禁止（未经维护者明确书面许可）**：
     - 公开分发、上传或托管任何编译后的构建产物、DLL、压缩包或创意工坊条目（含 Fork / 修改版）；
     - 未经许可再分发上游作者拥有的非代码资产（如 `ONI_Together/Assets/` 中的吉祥物/Logo 等素材）。
   - **结论**：在正式向 Steam 创意工坊或 GitHub Releases 公开发布编译包前，**必须先取得上游作者 `Lyraedan` 的明确书面许可**（或改为由上游合并/官方发布）。
2. **`oni-moono` 版权限制**
   - 上游项目 `tigin-backwards/oni-moono`（Steam Workshop `3837112063`）版权声明为 **`All Rights Reserved`**。
   - 经审计，`7e3eb417` 本地测试套件附带的 `oni-moono-2026.12.04.01-windows-x64.zip` 为官方未修改发行包（306/306 SHA-256 校验通过）。
   - **严禁** 将 `oni-moono` 安装包、`.exe` 或其文件重新上传至本项目的创意工坊条目或公共仓库。
3. **本仓库原创素材**
   - `docs/assets/workshop-preview.png` 为 100% 程序化原创矢量插画（无 Klei 官方美术、无上游吉祥物、无任何个人 IP/隐私信息），可安全用于预览封面。

---

## 2. 独立身份方案已定案（Option B：`staticID: ONI_Together_ServerHold`）

为彻底避免与上游创意工坊 `3630759126` 发生 `staticID` 与自动更新冲突，本分支已正式采用 **Option B（独立 Fork 身份）**：

- **`staticID`**：`ONI_Together_ServerHold`（`ONI_Together/ONI_Together.csproj` 新增 `<ModStaticId>`，`Directory.Build.targets` 默认回退 `$(AssemblyName)` 后输出 `staticID: $(ModStaticId)`）。
- **`title`**：`Oxygen Not Included Together (Server Hold)`。
- **`description`**：`Server Mode & Shared Universe fork of Oxygen Not Included Together (based on upstream by Lyraedan).`（`workshop_mod_override/mod.yaml` 附带中文能力摘要）。
- **`AssemblyName` 与存档兼容性**：**保留 `AssemblyName = ONI_Together`**（DLL 仍为 `ONI_Together.dll`，构建输出目录仍为 `ONI_Together_dev`），因此 **不破坏 `Protocol 39` 线上协议、现有存档、类型序列化或 Harmony 引用**。
- **上游自动更新绕过**：`ONI_Together/Updater/Updater.cs` 已将 `WORKSHOP_ID` 设为 `PublishedFileId_t.Invalid`（移除 `3630759126`），并在 `CheckForUpdate()` 中通过 `UpstreamUpdateCheckDisabled = true` 直接跳过上游 SteamUGC 查询，杜绝被上游不兼容包误提示或覆盖。
- **老玩家身份自动迁移**：`ONI_Together/SharedUniverse/LocalPlayerKey.cs` 新增 `LegacyStaticId = "ONI_Together"` 与 `TryMigrateLegacyGuidKey(targetPath)`。当 `mods/config/ONI_Together_ServerHold/player_key.txt` 尚不存在时，会自动校验并原子复制旧目录 `mods/config/ONI_Together/player_key.txt` 中合法的 `guid:` 键（保留旧文件不动），老玩家无需手动操作即可保留母星认领身份；若自定义过 PLib `config.json`，可按需手动复制。
- **共存提示**：本分支用户不应与上游 `ONI_Together`（`3630759126`）同时启用——虽然 `staticID` 已隔离不再冲突 `mods.json`，但两者包含相同的 Harmony Patch，双开仍会互相干扰。

> 注：如果未来以新创意工坊条目独立上线且希望启用更新检查，届时再将 `Updater.cs` 的 `WORKSHOP_ID` 填入新工坊 ID 并打开检查开关。

---

## 3. Steamworks 与预览图（`preview.png`）规范

- **AppID**：`457140`（Oxygen Not Included 本体）。
- **发布账号要求**：持有本体游戏的 Steam 账号，已在后台签署《Steam 创意工坊法律协议》；首次上传请使用 `steamcmd_template.vdf` 中的 `"visibility" "2"`（隐藏）进行内部验证，确认无误后再改为 `"0"`（公开）。
- **`preview.png` 要求**：
  - 文件大小：**必须 ≤ 1 MB**；
  - 宽高比：推荐 **16:9（`1280×720`）** 或 **1:1（`1024×1024`）**；
  - 仓库预制封面：[`docs/assets/workshop-preview.png`](../../../docs/assets/workshop-preview.png)（`1280×720` PNG，约 453 KB，远低于 1 MB 上限）。
  - 上传方式：直接将 `steamcmd_template.vdf` 的 `<PREVIEW_PNG>` 指向该文件，或复制为 staging 根目录的 `preview.png`。
- **占位符模板**：[`steamcmd_template.vdf`](./steamcmd_template.vdf) 已全部脱敏（`<STEAM_WORKSHOP_ID>`、`<CONTENT_FOLDER>`、`<PREVIEW_PNG>`、`<STEAM_USER>`、`<CHANGE_NOTE>`），严禁把填有真实密码或令牌的 VDF 提交到 Git。

---

## 4. 创意工坊包内容白名单与禁止清单

### 允许并必须包含的文件（仅纯净 Mod 本体）
- `ONI_Together.dll`（建议从干净脱敏构建产出，见下节路径脱敏说明）
- `mod.yaml`（使用 `workshop_mod_override/mod.yaml` 覆盖或确认构建产出文案）
- `mod_info.yaml`（`minimumSupportedBuild: 764025`、`version: 0.8.1-alpha`、`APIVersion: 2`）
- `assets/linux/oni_mp_ui_assets`
- `assets/mac/oni_mp_ui_assets`
- `assets/windows/oni_mp_ui_assets`
- `translations/de.po`、`translations/pl.po`、`translations/zh.po`
- `worldgen/clusters/OniTogetherSharedUniverse*.yaml`（全部 11 个共享宇宙布局文件）

### 严禁包含的文件
- **禁止** `OniMoono.exe`、`oni-moono-*.zip` 或任何 `.exe` / `.bat` / `.ps1` 安装与启动脚本；
- **禁止** Klei / Unity / 游戏目录 DLL（`Assembly-CSharp.dll`、`Unity*.dll`、`Ionic.Zip.dll`、`0Harmony.dll` 等）；
- **禁止** `ONI_Together.pdb`（实测 `7e3eb417` 的 `.pdb` 含构建机路径与 SourceLink URL，体积约 1.13 MB）；
- **禁止** 任何第三方 QoL Mod（DGSM2 `1838445101`、BetterInfoCards `1960947963`、BiggerCameraZoomOut `1717463209`、Blueprints fixed `2435244304`）；本 Mod 对它们**零硬依赖**（仅运行时反射软桥接）；
- **禁止** 游戏运行时生成的 `translations/translation_template.pot`（以及其他 `*.pot` / `*.tmp` / `*.bak` / `server.log`）；
- **禁止** 个人配置、`player_key.txt`、`dedicated_server.json`、`panel_config.json`、存档文件及任何私有密钥/IP。

---

## 5. `ONI_Together.csproj` / `Directory.Build.targets` 打包清理发现

1. **元数据动态生成**：`ONI_Together/ModAssets/` 内**没有**静态 `mod.yaml` 或 `mod_info.yaml`，均由 `Directory.Build.targets:5-31` 在编译期间从 `ONI_Together/ONI_Together.csproj`（含 `<ModStaticId>ONI_Together_ServerHold</ModStaticId>`、`<ModName>`、`<ModDescription>`）和 `Directory.Build.props` 生成。`workshop_mod_override/` 已与之同步保持一致。
2. **`.pdb` 无条件复制**：`Directory.Build.targets` 在 `CopyModsToDevFolder` 中无条件复制 `$(TargetDir)$(TargetName).pdb`；发布创意工坊 staging 目录时必须显式剔除 `.pdb`。
3. **`.pot` 自动生成与 `.gitignore` 规则**：`ONI_Together/Patches/LocalizationPatch.cs:41` 会在**每次游戏启动加载语言时**向 `<modDir>/translations/translation_template.pot` 写出模板文件，且 `Directory.Build.targets` 的 `Exclude` 目前仅排除 `*.afphoto`、`*.mo`、`*.afphoto~lock~`（未排除 `*.pot`、`*.bak`、`*.tmp`）。`.gitignore` 已加入 `ONI_Together/ModAssets/translations/translation_template.pot` 并修正 `/[Rr]elease/` 锚点（`tools/release/` 与 `docs/release/` 不再被忽略）；打包时仍**切勿直接复制运行过的 `mods/dev/ONI_Together_dev/` 目录**，必须从干净构建输出打包并显式排除 `*.pot`。
4. **翻译文件一致性提示**：审计发现仓库 `ONI_Together/ModAssets/translations/` 的 `de.po` / `pl.po` 与 `7e3eb417` 测试包中的大小略有差异（`zh.po` 为 76,951 B 完全一致）；正式上架前应从目标提交统一重新构建并比对。
5. **DLL 内嵌源码路径脱敏（已配置并经干净重建核验）**：审计确认旧 `7e3eb417` 构建的 `ONI_Together.dll` 无 PE `RSDS` 调试目录，但因 `Shared/Profiling/Profiler.cs:210,216` 使用 `[CallerFilePath]`，DLL 内嵌有 444 条构建机 UTF-16 源码路径。现已在 `Directory.Build.props` 启用 `<Deterministic>true</Deterministic>` 与 `<PathMap>$(MSBuildThisFileDirectory)=/src/</PathMap>`（所有项目继承）；经 Linux 干净构建环境重建后的 DLL（SHA-256 `521db1d4f7db4d5aeb98fc13a47f59c449c51fb7d8a87326b85c05aa64a37f89`）已通过 UTF-8/UTF-16 扫描确认 444/444 全部映射为 `/src/...`，无构建机路径残留。

---

## 6. `archived_versions/` 与游戏更新兼容策略

- 当前 `mod_info.yaml` 设为 `minimumSupportedBuild: 764025`（匹配上游 `NovBugFix` 基线，在 `U60-764961` 实测通过）。
- 当缺氧发布破坏性大更新、而部分联机玩家需要停留在旧游戏分支时，可按 Klei 官方规则在 Mod 根目录新增 `archived_versions/<version-tag>/`，为旧版本单独保留对应构建与 `mod_info.yaml`（含 `supportedContent`、`minimumSupportedBuild`、`version`、`APIVersion`）。
- **协议锁警告**：`ProtocolCompatibility.CurrentProtocolVersion = 39` 强校验主机与所有客户端的协议号及 `PacketFingerprint`；绝不可把不同协议号的 DLL 混放在根目录或引导不同版本玩家跨协议联机。

---

## 7. 本地开发版与创意工坊版共存警告（`mods.json`）

- 游戏允许同时存在 `mods/Dev/ONI_Together_dev`（本地解压/开发版，`distribution_platform = 4`）与 `mods/Steam/<工坊ID>`（创意工坊订阅版）。
- **切勿同时启用两份**！由于两者现在同为 `staticID: ONI_Together_ServerHold`，双开会引发加载冲突、UI 重复、甚至 `mods.json` 状态异常；且 `WorkshopModSyncRules` 仅对纯数字 Workshop ID 的 `Steam`/`Local` 副本去重，不处理 `Dev` 目录。
- **切换指引**：订阅创意工坊版本前，先在游戏 Mod 管理器关闭并移走 `mods/Dev/ONI_Together_dev`（**保留** `mods/config/ONI_Together_ServerHold/` 目录以保留设置与母星认领身份）；如需切回开发版，同样先取消勾选工坊版。
- **从旧版 `ONI_Together` 迁移**：首次启动时程序会自动校验并复制 `mods/config/ONI_Together/player_key.txt` 到 `mods/config/ONI_Together_ServerHold/player_key.txt`（旧文件保留）；如曾修改 PLib 游戏内 Mod 设置，请按需手动复制 `config.json`。同时务必在 `mods.json` 中停用旧版上游 `ONI_Together`（`3630759126`），避免 Harmony Patch 互相干扰。

---

## 8. 创意工坊订阅者如何获取 `oni-moono` 与专用服务器套件

- 创意工坊包为 **纯净 Mod 本体**，开箱支持原版 Unity Mono 运行时（Steam P2P 好友直连或 LAN/直连 IP）。
- **`ONI_Together.dll` 不强依赖 Moono**，且已支持 **原版 Mono 与 Moono 跨运行时互通**。
- 希望提升帧率/降低内存占用（CoreCLR）或部署 7×24h 专用服务器与 Web 控制看板的用户，请从以下官方渠道按需获取：
  - **`oni-moono`**：官方仓库 `https://github.com/tigin-backwards/oni-moono` 或 Steam 创意工坊 `3837112063`；联机时须将 `settings.json`（UTF-8 无 BOM）的 8 个 `gameTweaks` 项（`off-screen-conveyors`、`sim-step-pace`、`low-fps-timing`、`fast-conduit-sorts`、`fast-partitioner-events`、`brain-rate`、`off-world-fallers`、`fast-particle-collision`）设为 `false`，并设 `"sandbox": "off"`。
  - **源码仓库、一键开服脚本与说明**：见 `https://github.com/LyVin9527/ONI-Together-ServerHold`（默认分支 `main`，仅托管源代码与文档；若未来获准公开发布编译包，亦通过该仓库 Releases 发布）及 `docs/release/WINDOWS_HOSTING_GUIDE.md`、`docs/release/AGENT_INSTALL.md`。
  - **端口参考**：
    - 专用服务器模式：游戏默认 `UDP 7777` + 存档传输 `TCP 7778`（注：Web 控制面板默认配置项 `gamePort` 为 `7877`，对应 `7877/7878`，部署时请保持两端一致）；
    - 房主模式（Listen Host）：默认 `UDP 8090` + 存档传输 `TCP 8091`；
    - Steamworks P2P：无需端口转发；
    - Web 控制面板：默认 `18080`；内部桥接 `127.0.0.1:18081` **严禁映射公网**。

---

## 9. 上架前最终勾选表

- [x] 已完成 Option B 独立身份切换（`staticID: ONI_Together_ServerHold`、`AssemblyName` 保持 `ONI_Together`、`Updater.cs` 已禁用上游 `3630759126`、`LocalPlayerKey.cs` 已实现旧 `player_key.txt` 自动迁移）
- [x] 已在 `Directory.Build.props` 配置 `<Deterministic>true</Deterministic>` 与 `<PathMap>$(MSBuildThisFileDirectory)=/src/</PathMap>`
- [x] 已修正 `.gitignore`（`/[Rr]elease/` 锚点 + 忽略 `translation_template.pot`、本地私有目录与 `server.log`）
- [ ] 已取得上游作者 `Lyraedan` 关于公开分发编译包（及所需非代码资产）的明确书面许可
- [x] 已通过 Linux 干净构建环境重建并验证 `ONI_Together.dll`（`521db1d4...`）无构建机绝对路径残留、单测 `783/783` 与 Cecil 审计通过（公开发布前按需补充实机联机回归）
- [ ] 已准备纯净 staging 目录（仅含第 4 节白名单文件；0 个 `.pdb`/`.exe`/`.pot`/`.ps1`/Klei DLL/第三方 Mod/`oni-moono`）
- [ ] 已覆盖核对 `mod.yaml`（`staticID: ONI_Together_ServerHold`）与 `mod_info.yaml`（`minimumSupportedBuild: 764025`、`APIVersion: 2`、YAML 语法校验通过）
- [ ] 已确认 `preview.png` ≤ 1 MB（`docs/assets/workshop-preview.png` 为 `1280×720` / ~455 KB）
- [ ] 已复制 `docs/release/STEAM_WORKSHOP.md` 中的中英文说明至工坊详情页
- [ ] 已用 `visibility: 2` 隐藏条目完成订阅、进服、建档、重连、旧 `player_key.txt` 迁移与 `mods.json` 切换测试后，再切换为公开

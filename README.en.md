<div align="center">

<img src="docs/assets/workshop-preview.png" alt="ONI Together Shared Universe & Dedicated Server Cover" width="760" />

# ONI Together — Server Hold (Server Mode & Shared Universe)

**Enhanced multiplayer fork of [Lyraedan/Oxygen_Not_Included_Together](https://github.com/Lyraedan/Oxygen_Not_Included_Together)**

[![Protocol](https://img.shields.io/badge/Protocol-39-0ea5e9?style=flat-square)](#version--protocol)
[![Game Build](https://img.shields.io/badge/ONI-U60%20(min%20764025)-14b8a6?style=flat-square)](#version--protocol)
[![Platform](https://img.shields.io/badge/Platform-Windows%20x64-3b82f6?style=flat-square)](#quick-start)
[![Runtime](https://img.shields.io/badge/Runtime-Mono%20%E2%86%94%20OniMoono-f59e0b?style=flat-square)](#pure-mod-release--onimoono)
[![Release](https://img.shields.io/badge/Release-v0.8.1--p39-6366f1?style=flat-square)](docs/release/GITHUB_RELEASE_NOTES.md)
[![License](https://img.shields.io/badge/License-Source--Available%20(v1.0)-ef4444?style=flat-square)](LICENSE.md)

[简体中文](README.md) | **English**

</div>

---

> [!IMPORTANT]
> **Upstream Credit & License**: Based on [Lyraedan/Oxygen_Not_Included_Together](https://github.com/Lyraedan/Oxygen_Not_Included_Together) (upstream `v0.8.1`, Steam Workshop [`3630759126`](https://steamcommunity.com/sharedfiles/filedetails/?id=3630759126)). Governed by **[Lyraedan ONI Together License v1.0](LICENSE.md)** (custom **source-available** license, NOT open source): public source forks are permitted, while **publishing compiled binaries, release packages, or Workshop builds requires explicit written permission from the upstream maintainer (Luke Rapkin / Lyraedan)**.

---

## Feature Highlights

| Area | Highlights | Verified Specs / Notes |
| :--- | :--- | :--- |
| **Dedicated Server Mode** | 7×24h authoritative host, MMO-like Hot-Join, disconnect auto-pause, empty-server freeze | 64-bit `MonotonicClock`, Ghost-Host cleanup, headless `OniMoono` or Vanilla Unity Mono |
| **Shared Universe (6–24 Worlds)** | Each player claims a home asteroid inside one Spaced Out cluster, with per-world printing pods, per-player research queues, per-player schedules, and cross-planet pod mail | 11 cluster layouts: 2–5 homes (12–15 worlds), 6 homes (16 worlds), 8 homes classic (24 worlds), 12 homes large (32 worlds) |
| **Per-Planet Pause & Live Rollback** | Independent planet pause/stasis & day clocks; self-service single-planet rollback without restarting the server | `LiveWorldSwapService` live in-place swaps (auto full-reload fallback) + Quick-SL checkpoints (`Ctrl+F5` / `Ctrl+F9`) |
| **Sim-Edge 64-Tick & Conduit Freeze** | 64-tick poll rate, sim-edge cell/conduit/logic deltas, ordered cell stream, logic tick bundle, conduit freeze re-phasing | 60 fps local 1× viewport cell P50 20–28 ms, 3× P50/P95 27/54 ms; 3-layer vacuum desync guard |
| **B0 Client Native Mirror** | Freezes client native sim step via central write allowlist + 1 Hz thermal (building/item temp & rot) and DLC1 radiation overlays | Large-save 3× client FPS: **51.3 fps** (vs 14.7 fps mirror off); runtime toggle `synccfg nativemirror=0/1` |
| **Web Control Panel (`tools/web-panel`)** | Node.js 24 single-port UI (no `node-gyp`): multi-save library, 5-step worldgen wizard, ECharts telemetry, players/worlds matrix, log search & backups | Scrypt-hashed auth + signed HttpOnly cookie + rate limit; loopback-only bridge `127.0.0.1:18081` |

## Web Control Panel Demo

![Server Mode Web Control Panel Screenshot](docs/assets/web-panel-poster.png)

*Static screenshot: real `tools/web-panel` dashboard overview (1280×720, KPIs & ECharts telemetry, 100% synthetic sanitized data).*

![Server Mode Web Control Panel Demo](docs/assets/web-panel-demo.gif)

*Animated walkthrough (~1.13 MB, 1280×720) using 100% synthetic sanitized demo data (`示范星系-Demo`, `play.example.com:7877`, `100.64.0.5:7877`, `192.168.1.100:7877`).*

---

## Pure Mod Release & OniMoono

- **Zero bundled 3rd-party QoL mods**: Only `ONI_Together_dev` is installed/enabled (no `DGSM2`, `BetterInfoCards`, `BiggerCameraZoomOut`, or `Blueprints fixed`). Zero hard C# dependencies; optional runtime reflection bridges only.
- **OniMoono (`v2026.12.04.01`) is official & unmodified**: `oni-moono-2026.12.04.01-windows-x64.zip` (`45,870,207` B, SHA-256 `d2c064c3e732b876a59b99aca2d285d6539052fbd962bd9ae8621878e9e19a6e`, 306/306 verified) comes from [tigin-backwards/oni-moono](https://github.com/tigin-backwards/oni-moono/releases/tag/v2026.12.04.01) (Workshop [`3837112063`](https://steamcommunity.com/sharedfiles/filedetails/?id=3837112063)). Because it is **All Rights Reserved**, public repos/releases **never redistribute it** — our Windows launchers download it directly from GitHub Releases and verify SHA-256 (or accept `-MoonoZip`).
- **MP-safe `settings.json` pins** (UTF-8, no BOM): `"sandbox": "off"` plus 8 `gameTweaks` set to `false`: `off-screen-conveyors`, `sim-step-pace`, `low-fps-timing`, `fast-conduit-sorts`, `fast-partitioner-events`, `brain-rate`, `off-world-fallers`, `fast-particle-collision`.
- **Mono ↔ Moono cross-play**: Fully supported (`DeterministicHash` FNV-1a + dynamic shader bundle selection + null-safe `MoonoDedicatedBridge`). Stock official `v2026.12.04.01` enters dedicated mode via `--headless --run-home ...` + `ONI_TOGETHER_DEDICATED=1` / `ONI_DEDICATED_RUN_HOME` without needing the private fork's `--dedicated-server` runtime.

---

## Quick Start

All peers must run the same ONI build (tested U60-764961; min `764025`), identical DLCs, and the exact same `ONI_Together.dll` (**Protocol 39**).

1. **AI Agent One-Click Install (Doubao / ChatGPT / Claude / Cursor / Antigravity)**: follow **[docs/release/AGENT_INSTALL.md](docs/release/AGENT_INSTALL.md)** (Chinese deterministic checklist + copy-paste prompt).
2. **Windows Dedicated Server**: double-click `一键启动-专用服务器.bat` or run:
   ```powershell
   .\start_dedicated_server_wizard.ps1 -Mode setup -AutoNew -Homes 6 -Port 7777 -ConfigureFirewall -WithWebPanel
   .\start_dedicated_server_wizard.ps1 -Mode start -Port 7777
   ```
   (Supports `-NoMoono`, `-MoonoZip`, `-LanWebPanel`, `-SaveName`, `-Seed`, `-MaxPlayers`, `-Mode stop|status|update|install-moono`.)
3. **Windows Listen Host (play & host together)**: double-click `一键启动-房主模式.bat` or run:
   ```powershell
   .\start_host_listen.ps1 -Mode setup -ConfigureFirewall
   .\start_host_listen.ps1 -Mode launch   # passes SteamAppId=457140 and -- "<GameDir>\OxygenNotIncluded.exe"
   ```
   (Use `一键更新Mod.bat` for mod updates or `-Mode restore` to restore your previous `mods.json`.)

For full hosting, port-forwarding, Tailscale/ZeroTier, backup, and troubleshooting details, see [docs/release/WINDOWS_HOSTING_GUIDE.md](docs/release/WINDOWS_HOSTING_GUIDE.md) (Chinese).

---

## Networking & Ports

| Mode / Service | Default Port(s) | Forward / Firewall | Notes |
| :--- | :--- | :--- | :--- |
| Dedicated Server (game / save transfer) | **UDP `7777` / TCP `7778`** | Yes (inbound) | Code default (`DedicatedServerConfigData.DefaultPort = 7777`; TCP is always `port + 1`) |
| Web Panel Managed Default | **UDP `7877` / TCP `7878`** | Yes (if using panel defaults) | `tools/web-panel/server/src/config.ts` defaults to `gamePort = 7877` — keep matched with server |
| Listen Host (LAN / Direct IP) | **UDP `8090` / TCP `8091`** | Only for IP/Direct | `LanSettings.Port = 8090` (`+1` for TCP save transfer) |
| Steamworks P2P Lobby | Steam Relay | **No** | NAT traversal via Steam friends/lobby |
| Web Control Panel (optional) | **TCP `18080`** | Admin only | Wizard defaults to `127.0.0.1:18080`; `-LanWebPanel` binds `0.0.0.0:18080` (use strong password + HTTPS proxy or Tailscale) |
| Dedicated Web Bridge | **`127.0.0.1:18081`** | **NEVER expose** | Loopback-only game-to-panel IPC (`DedicatedWebBridge`) |

---

## Version & Protocol

- **Clean public repository**: [LyVin9527/ONI-Together-ServerHold](https://github.com/LyVin9527/ONI-Together-ServerHold) (default branch `main`, single clean zero-history source-only commit; prior development repo set private, no compiled binaries or `oni-moono` redistributed).
- Branch: `main` (based on upstream `v0.8.1` / `450822e0`), independent **Option B** identity
- Protocol: `ProtocolCompatibility.CurrentProtocolVersion = 39`
- Mod metadata: `title: Oxygen Not Included Together (Server Hold)`, `staticID: ONI_Together_ServerHold`, `version: 0.8.1-alpha`, `minimumSupportedBuild: 764025`, `APIVersion: 2` (`AssemblyName` remains `ONI_Together.dll` for save/Harmony compatibility; upstream `3630759126` auto-update check is disabled; settings and the LAN identity key stay in `mods/config/ONI_Together/` (named after the assembly, not the `staticID`), nothing needs migrating)
- Clean `<PathMap>` `ONI_Together.dll` SHA-256 (`8,379,904` B, 0 build-host paths, `.pdb` excluded): `521db1d4f7db4d5aeb98fc13a47f59c449c51fb7d8a87326b85c05aa64a37f89`
- Steam Workshop prep & notes: [docs/release/STEAM_WORKSHOP.md](docs/release/STEAM_WORKSHOP.md)
- Release notes: [docs/release/GITHUB_RELEASE_NOTES.md](docs/release/GITHUB_RELEASE_NOTES.md)

## Build from Source

1. Copy `Directory.Build.props.default` to `Directory.Build.props.user` (git-ignored) and set `<GameLibsFolder>` and `<ModFolder>`.
2. Run:
   ```bash
   dotnet tool restore
   dotnet build ONI_Together/ONI_Together.csproj -c Release
   dotnet test tests/ONI_Together.Core.Tests/ONI_Together.Core.Tests.csproj -c Release
   ```
   (On Linux, set `DOTNET_ROLL_FORWARD=Major` when invoking the pinned publicizer/refasmer tools.)
3. Optional Web Control Panel (Node.js 24): see [`tools/web-panel/README.md`](tools/web-panel/README.md).

## License & Credits

- Upstream: [Lyraedan/Oxygen_Not_Included_Together](https://github.com/Lyraedan/Oxygen_Not_Included_Together) (Copyright © 2025–2026 Luke Rapkin)
- Optional external runtime: [tigin-backwards/oni-moono](https://github.com/tigin-backwards/oni-moono) (All Rights Reserved; not redistributed)
- License: **[Lyraedan ONI Together License v1.0](LICENSE.md)** (source-available, NOT open source).

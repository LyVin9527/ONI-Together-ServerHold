<#
.SYNOPSIS
    ONI Together (Protocol 39) Windows 房主模式（Listen Host）一键安装与启动脚本。
.DESCRIPTION
    适合边玩边开房的玩家（无需部署独立专用服务器）。
    仅安装纯净版 ONI_Together_dev（不含任何第三方 QoL Mod，不含 .pdb）。
    默认支持官方未修改版 oni-moono v2026.12.04.01（自动下载或通过 -MoonoZip 离线校验），
    自动写入 8 项联机安全 gameTweaks=false 与 sandbox=off（UTF-8 无 BOM），
    启动时使用 `OniMoono.exe -- "<GameDir>\OxygenNotIncluded.exe"` 避免 SteamClient 90 秒等待。
    也支持 -NoMoono 使用原版 Unity Mono（Mono 与 Moono 跨运行时互通）。

.EXAMPLE
    .\start_host_listen.ps1 -Mode setup
.EXAMPLE
    .\start_host_listen.ps1 -Mode launch
.EXAMPLE
    .\start_host_listen.ps1 -Mode launch -NoMoono
.EXAMPLE
    .\start_host_listen.ps1 -Mode update
.EXAMPLE
    .\start_host_listen.ps1 -Mode restore -RemoveMoono
#>
[CmdletBinding()]
param(
    [ValidateSet('menu', 'setup', 'launch', 'update', 'status', 'install-moono', 'restore')]
    [string]$Mode = 'menu',

    [string]$GameDir = '',
    [int]$Port = 8090,
    [switch]$NoMoono,
    [string]$MoonoZip = '',
    [switch]$ConfigureFirewall,
    [switch]$OnlyThisMod,
    [switch]$RemoveMoono,
    [string]$ModSource = '',
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# ---- 常量与校验清单（Protocol 39 / Option B ONI_Together_ServerHold / oni-moono v2026.12.04.01） ----
$KitRoot             = Split-Path -Parent $MyInvocation.MyCommand.Path
$ModFolderName       = 'ONI_Together_dev'
$ModStaticId         = 'ONI_Together_ServerHold'
$ModDisplayTitle     = 'Oxygen Not Included Together (Server Hold)'
$ExpectedDllSha256   = '521db1d4f7db4d5aeb98fc13a47f59c449c51fb7d8a87326b85c05aa64a37f89'
$ProtocolVersion     = 39
$MoonoVersion        = '2026.12.04.01'
$MoonoZipFileName    = "oni-moono-$MoonoVersion-windows-x64.zip"
$ExpectedMoonoSha256 = 'd2c064c3e732b876a59b99aca2d285d6539052fbd962bd9ae8621878e9e19a6e'
$MoonoDownloadUrl    = "https://github.com/tigin-backwards/oni-moono/releases/download/v$MoonoVersion/$MoonoZipFileName"
$MoonoRoot           = Join-Path $env:LOCALAPPDATA 'oni-moono'
$MoonoPlayerDir      = Join-Path $MoonoRoot 'player'
$MoonoExePath        = Join-Path $MoonoPlayerDir 'OniMoono.exe'
$MoonoSettingsPath   = Join-Path $env:USERPROFILE 'AppData\LocalLow\Klei\Oxygen Not Included\oni-moono\settings.json'

$KleiDir             = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Klei\OxygenNotIncluded'
$ModsJsonPath        = Join-Path $KleiDir 'mods\mods.json'
$ModInstallDir       = Join-Path $KleiDir "mods\Dev\$ModFolderName"
$BackupDir           = Join-Path $KleiDir 'oni_together_host'
$ModsJsonBackup      = Join-Path $BackupDir 'mods.json.original'
$MoonoSettingsBackup = Join-Path $BackupDir 'moono-settings.json.original'
$FirewallRulePrefix  = 'ONI Together Listen Host'
$Utf8NoBom           = New-Object System.Text.UTF8Encoding($false)

$MpSafeFalseTweaks = @(
    'off-screen-conveyors',
    'sim-step-pace',
    'low-fps-timing',
    'fast-conduit-sorts',
    'fast-partitioner-events',
    'brain-rate',
    'off-world-fallers',
    'fast-particle-collision'
)

$ForbiddenCopySuffixes = @('.pdb', '.pot', '.bak', '.tmp', '.log', '.afphoto', '.afphoto~lock~', '.mo')

function Get-JsonPropValue {
    param($Object, [string]$Name, $Default = $null)
    if ($null -eq $Object) { return $Default }
    $prop = $Object.PSObject.Properties[$Name]
    if ($null -eq $prop) { return $Default }
    return $prop.Value
}

if ($Port -lt 1 -or $Port -gt 65534) {
    throw "Port 必须在 1..65534 范围内（TCP 存档传输占用 Port+1），当前值：$Port"
}

function Write-Utf8NoBomFile {
    param([string]$Path, [string]$Content)
    $parent = Split-Path -Parent $Path
    if (-not [string]::IsNullOrWhiteSpace($parent) -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    $tmp = "$Path.tmp"
    [System.IO.File]::WriteAllText($tmp, $Content, $Utf8NoBom)
    Move-Item -LiteralPath $tmp -Destination $Path -Force
}

function Assert-GameClosed {
    $procs = @(Get-Process -Name 'OxygenNotIncluded', 'OniMoono' -ErrorAction SilentlyContinue)
    if ($procs.Count -gt 0) {
        $names = ($procs | Select-Object -ExpandProperty Name -Unique) -join ', '
        throw "请先保存并关闭正在运行的缺氧进程：$names"
    }
}

function Resolve-GameDirectory {
    param([string]$ExplicitDir)
    if (-not [string]::IsNullOrWhiteSpace($ExplicitDir)) {
        $full = [System.IO.Path]::GetFullPath($ExplicitDir)
        if (-not (Test-Path -LiteralPath (Join-Path $full 'OxygenNotIncluded_Data\Managed'))) {
            throw "指定的 -GameDir 不是有效的缺氧安装目录：$full"
        }
        return $full
    }

    $candidates = New-Object System.Collections.Generic.List[string]
    $steamPath = (Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if ($steamPath) {
        $steamRoot = $steamPath -replace '/', '\'
        $candidates.Add([System.IO.Path]::Combine($steamRoot, 'steamapps\common\OxygenNotIncluded'))
        $vdf = [System.IO.Path]::Combine($steamRoot, 'steamapps\libraryfolders.vdf')
        if (Test-Path -LiteralPath $vdf) {
            foreach ($line in (Get-Content -LiteralPath $vdf -Encoding UTF8 -ErrorAction SilentlyContinue)) {
                if ($line -match '"path"\s+"([^"]+)"') {
                    $lib = $Matches[1] -replace '\\\\', '\'
                    $candidates.Add([System.IO.Path]::Combine($lib, 'steamapps\common\OxygenNotIncluded'))
                }
            }
        }
    }

    foreach ($drv in @('C', 'D', 'E', 'F', 'G')) {
        if (-not (Test-Path -LiteralPath "${drv}:\")) { continue }
        $candidates.Add("${drv}:\SteamLibrary\steamapps\common\OxygenNotIncluded")
        $candidates.Add("${drv}:\Program Files (x86)\Steam\steamapps\common\OxygenNotIncluded")
        $candidates.Add("${drv}:\Games\OxygenNotIncluded")
    }

    foreach ($cand in ($candidates | Select-Object -Unique)) {
        if (Test-Path -LiteralPath (Join-Path $cand 'OxygenNotIncluded_Data\Managed')) {
            return [System.IO.Path]::GetFullPath($cand)
        }
    }
    throw '未自动找到缺氧（Oxygen Not Included）安装目录，请使用 -GameDir "<路径>" 手动指定。'
}

function Resolve-ModSourceDirectory {
    param([string]$ExplicitDir)
    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace($ExplicitDir)) { $candidates += $ExplicitDir }
    $candidates += (Join-Path $KitRoot $ModFolderName)
    $candidates += (Join-Path (Split-Path -Parent $KitRoot) $ModFolderName)

    foreach ($cand in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($cand) -and (Test-Path -LiteralPath (Join-Path $cand 'ONI_Together.dll'))) {
            return [System.IO.Path]::GetFullPath($cand)
        }
    }
    throw "未找到 Mod 目录（缺少 ONI_Together.dll）。请确认套件内存在 '$ModFolderName\' 或通过 -ModSource 指定。"
}

function Test-ModDllSha256 {
    param([string]$DllPath, [switch]$AllowMismatch)
    $hash = (Get-FileHash -LiteralPath $DllPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $ExpectedDllSha256) {
        if ($AllowMismatch) {
            Write-Warning "DLL SHA-256 与基线不一致（已因 -Force 继续）：$hash"
            return $hash
        }
        throw "ONI_Together.dll SHA-256 校验失败：$hash`n预期值：$ExpectedDllSha256"
    }
    return $hash
}

function Install-CleanMod {
    param([switch]$AllowMismatch)
    $src = Resolve-ModSourceDirectory -ExplicitDir $ModSource
    $null = Test-ModDllSha256 -DllPath (Join-Path $src 'ONI_Together.dll') -AllowMismatch:$AllowMismatch

    if (Test-Path -LiteralPath $ModInstallDir) {
        Remove-Item -LiteralPath $ModInstallDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $ModInstallDir -Force | Out-Null

    $srcFull = [System.IO.Path]::GetFullPath($src).TrimEnd('\')
    foreach ($file in (Get-ChildItem -LiteralPath $srcFull -Recurse -File)) {
        $ext = $file.Extension.ToLowerInvariant()
        if ($ForbiddenCopySuffixes -contains $ext -or $file.Name.EndsWith('.afphoto~lock~', [System.StringComparison]::OrdinalIgnoreCase)) {
            continue
        }
        $rel = $file.FullName.Substring($srcFull.Length + 1)
        $dest = Join-Path $ModInstallDir $rel
        $destParent = Split-Path -Parent $dest
        if (-not (Test-Path -LiteralPath $destParent)) {
            New-Item -ItemType Directory -Path $destParent -Force | Out-Null
        }
        Copy-Item -LiteralPath $file.FullName -Destination $dest -Force
    }

    $hash = Test-ModDllSha256 -DllPath (Join-Path $ModInstallDir 'ONI_Together.dll') -AllowMismatch:$AllowMismatch
    Write-Host "[OK] 已安装纯净 Mod -> $ModInstallDir" -ForegroundColor Green
    Write-Output "MOD_INSTALLED=$ModInstallDir"
    Write-Output "MOD_DLL_SHA256=$hash"
}

function Update-UserModsJson {
    if (-not (Test-Path -LiteralPath $ModsJsonPath)) {
        throw "未找到 $ModsJsonPath — 请先启动一次缺氧到达主菜单并正常退出后再运行安装。"
    }
    New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null
    if (-not (Test-Path -LiteralPath $ModsJsonBackup)) {
        Copy-Item -LiteralPath $ModsJsonPath -Destination $ModsJsonBackup -Force
        Write-Host "[备份] 原有 mods.json -> $ModsJsonBackup"
    }

    $json = Get-Content -LiteralPath $ModsJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $entry = [pscustomobject]@{
        label = [pscustomobject]@{
            distribution_platform = 4
            id                    = $ModFolderName
            title                 = $ModDisplayTitle
            version               = -448208471
        }
        status         = 1
        enabled        = $true
        enabledForDlc  = @('', 'EXPANSION1_ID')
        crash_count    = 0
        reinstall_path = $null
        staticID       = $ModStaticId
    }

    $list = New-Object System.Collections.Generic.List[object]
    $found = $false
    foreach ($m in @($json.mods)) {
        $isOurs = ($m.label.id -eq $ModFolderName -and [int]$m.label.distribution_platform -eq 4)
        if ($isOurs) {
            $m.enabled = $true
            $m.enabledForDlc = @('', 'EXPANSION1_ID')
            $m.crash_count = 0
            $m.staticID = $ModStaticId
            $m.label.title = $ModDisplayTitle
            $found = $true
        } elseif ($OnlyThisMod) {
            $m.enabled = $false
            $m.enabledForDlc = @()
        } else {
            if ($m.enabled -and ($m.staticID -in @('ONI_Together', $ModStaticId))) {
                Write-Warning "检测到另一个已启用的联机 Mod（staticID=$($m.staticID), id=$($m.label.id)），请勿与 $ModStaticId 同时启用避免冲突！"
            }
            if ($m.enabled -and [string]$m.label.id -eq '2018291283') {
                Write-Warning '检测到已启用 Mod Updater（2018291283），联机时可能引起兼容性异常，建议暂时关闭。'
            }
        }
        $list.Add($m)
    }
    if (-not $found) {
        $list.Add($entry)
    }
    $json.mods = $list.ToArray()
    $json.mod_load_in_progress = $false
    Write-Utf8NoBomFile -Path $ModsJsonPath -Content (($json | ConvertTo-Json -Depth 20) + "`n")
    Write-Output "MODS_JSON_OK=$ModsJsonPath"
}

function Write-MpSafeMoonoSettings {
    $dir = Split-Path -Parent $MoonoSettingsPath
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    $obj = [ordered]@{}
    if (Test-Path -LiteralPath $MoonoSettingsPath) {
        New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null
        if (-not (Test-Path -LiteralPath $MoonoSettingsBackup)) {
            Copy-Item -LiteralPath $MoonoSettingsPath -Destination $MoonoSettingsBackup -Force
        }
        try {
            $parsed = Get-Content -LiteralPath $MoonoSettingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($prop in $parsed.PSObject.Properties) {
                $obj[$prop.Name] = $prop.Value
            }
        } catch {
            Write-Warning "现有 settings.json 无法解析，将重置为联机安全配置：$MoonoSettingsPath"
            $obj = [ordered]@{}
        }
    }
    $tweaks = [ordered]@{}
    if ($obj.Contains('gameTweaks') -and $null -ne $obj['gameTweaks']) {
        foreach ($prop in $obj['gameTweaks'].PSObject.Properties) {
            $tweaks[$prop.Name] = $prop.Value
        }
    }
    foreach ($key in $MpSafeFalseTweaks) {
        $tweaks[$key] = $false
    }
    $obj['gameTweaks'] = $tweaks
    $obj['sandbox'] = 'off'
    Write-Utf8NoBomFile -Path $MoonoSettingsPath -Content (($obj | ConvertTo-Json -Depth 12) + "`n")
    Write-Output "MOONO_SETTINGS_OK=$MoonoSettingsPath"
}

function Resolve-OrDownloadMoonoZip {
    param([string]$ExplicitZip)
    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace($ExplicitZip)) { $candidates += $ExplicitZip }
    $candidates += (Join-Path $KitRoot "oni-moono\$MoonoZipFileName")
    $candidates += (Join-Path $KitRoot $MoonoZipFileName)

    foreach ($cand in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($cand) -and (Test-Path -LiteralPath $cand)) {
            $full = [System.IO.Path]::GetFullPath($cand)
            $hash = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($hash -ne $ExpectedMoonoSha256) {
                throw "本地 Moono 压缩包 SHA-256 不匹配：$hash`n文件：$full`n预期：$ExpectedMoonoSha256"
            }
            Write-Host "[OK] 使用本地官方 Moono 压缩包（SHA-256 校验通过）：$full" -ForegroundColor Green
            return $full
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($ExplicitZip)) {
        throw "指定的 -MoonoZip 不存在：$ExplicitZip"
    }

    $cacheDir = Join-Path $MoonoRoot 'cache'
    New-Item -ItemType Directory -Path $cacheDir -Force | Out-Null
    $cached = Join-Path $cacheDir $MoonoZipFileName
    if (Test-Path -LiteralPath $cached) {
        if ((Get-FileHash -LiteralPath $cached -Algorithm SHA256).Hash.ToLowerInvariant() -eq $ExpectedMoonoSha256) {
            return $cached
        }
        Remove-Item -LiteralPath $cached -Force
    }

    Write-Host "[下载] 正在从官方 GitHub Release 获取未修改版 oni-moono v$MoonoVersion ..." -ForegroundColor Cyan
    Write-Host "       $MoonoDownloadUrl"
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $tmp = "$cached.download"
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force }
    try {
        Invoke-WebRequest -Uri $MoonoDownloadUrl -OutFile $tmp -UseBasicParsing -TimeoutSec 300
    } catch {
        if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force }
        throw "下载官方 oni-moono 失败：$($_.Exception.Message)`n可手动下载并传入 -MoonoZip，或追加 -NoMoono 使用原版 Mono。"
    }
    $hash = (Get-FileHash -LiteralPath $tmp -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $ExpectedMoonoSha256) {
        Remove-Item -LiteralPath $tmp -Force
        throw "下载的 oni-moono SHA-256 校验失败：$hash (预期 $ExpectedMoonoSha256)"
    }
    Move-Item -LiteralPath $tmp -Destination $cached -Force
    return $cached
}

function Install-OfficialMoono {
    $zipPath = Resolve-OrDownloadMoonoZip -ExplicitZip $MoonoZip
    $staging = Join-Path $MoonoRoot '.staging_extract'
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
    Expand-Archive -LiteralPath $zipPath -DestinationPath $staging -Force

    $exeItem = Get-ChildItem -LiteralPath $staging -Filter 'OniMoono.exe' -Recurse | Select-Object -First 1
    if ($null -eq $exeItem) {
        Remove-Item -LiteralPath $staging -Recurse -Force
        throw "压缩包中未找到 OniMoono.exe：$zipPath"
    }
    $srcPlayer = $exeItem.Directory.FullName

    if (Test-Path -LiteralPath $MoonoPlayerDir) {
        Remove-Item -LiteralPath $MoonoPlayerDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $MoonoRoot -Force | Out-Null
    Copy-Item -LiteralPath $srcPlayer -Destination $MoonoPlayerDir -Recurse -Force
    $notice = Get-ChildItem -LiteralPath $staging -Filter 'NOTICE.txt' -Recurse | Select-Object -First 1
    if ($null -ne $notice) {
        Copy-Item -LiteralPath $notice.FullName -Destination (Join-Path $MoonoRoot 'NOTICE.txt') -Force
    }
    Remove-Item -LiteralPath $staging -Recurse -Force
    Get-ChildItem -LiteralPath $MoonoPlayerDir -Recurse -File | Unblock-File -ErrorAction SilentlyContinue

    Write-Output "MOONO_INSTALLED=$MoonoExePath (v$MoonoVersion, sha256 ok)"
    Write-MpSafeMoonoSettings
    $launchOpt = "`"$MoonoExePath`" -- %command%"
    Write-Output "STEAM_LAUNCH_OPTIONS=$launchOpt"
    try { Set-Clipboard -Value $launchOpt } catch { }
    Write-Host ''
    Write-Host '[Steam 启动项] 已复制到剪贴板，可在 Steam -> 缺氧 -> 属性 -> 启动选项 中粘贴：' -ForegroundColor Cyan
    Write-Host "               $launchOpt" -ForegroundColor Green
}

function Add-HostFirewallRules {
    if (-not $ConfigureFirewall) { return }
    foreach ($entry in @(@('UDP', $Port), @('TCP', ($Port + 1)))) {
        $proto = $entry[0]; $lp = $entry[1]
        $name = "$FirewallRulePrefix $proto $lp"
        if (Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue) {
            Write-Output "FIREWALL_EXISTS=$proto/$lp"
            continue
        }
        try {
            New-NetFirewallRule -DisplayName $name -Direction Inbound -Protocol $proto -LocalPort $lp -Action Allow -Profile Any | Out-Null
            Write-Host "[OK] 已添加防火墙入站规则：$proto $lp" -ForegroundColor Green
            Write-Output "FIREWALL_ADDED=$proto/$lp"
        } catch {
            Write-Warning "添加防火墙规则失败（$proto/$lp）：请以管理员身份运行，或仅使用 Steam P2P 无需端口转发。"
        }
    }
}

function Show-HostingGuide {
    Write-Host ''
    Write-Host '================ 游戏内开房指引 ================' -ForegroundColor Cyan
    Write-Host '1. Steam 好友直连（推荐，无需端口转发 / 无需公网 IP）：'
    Write-Host '   - 保持 Steam 在线 -> 进入主界面 -> 多人联机 -> 创建房间（Steam 大厅）'
    Write-Host '   - 在 Steam 好友列表邀请好友，或好友点击「加入游戏」。'
    Write-Host ''
    Write-Host "2. 局域网 / 直连 IP / Tailscale / ZeroTier（端口：UDP $Port + TCP $($Port + 1)）："
    Write-Host "   - 游戏流量：UDP $Port   |   存档传输：TCP $($Port + 1)"
    Write-Host '   - 若跨公网直连，请在路由器将上述端口转发到本机（或改用 Tailscale/ZeroTier 组网）。'
    Write-Host ''
    Write-Host '3. 运行时兼容：原版 Unity Mono 与 OniMoono 支持跨运行时互通（协议号与 Mod 版本必须一致）。'
    Write-Host "4. 身份迁移：独立 staticID 为 $ModStaticId；旧版 mods/config/ONI_Together/player_key.txt 会在首次启动时自动复制迁移。"
    Write-Host '================================================' -ForegroundColor Cyan
}

function Invoke-ListenSetup {
    Assert-GameClosed
    $resolvedGame = Resolve-GameDirectory -ExplicitDir $GameDir
    Install-CleanMod -AllowMismatch:$Force
    Update-UserModsJson
    Add-HostFirewallRules
    if (-not $NoMoono) {
        Install-OfficialMoono
    } else {
        Write-Output 'MOONO_SKIPPED=True (-NoMoono)'
    }
    Write-Output "SETUP_OK=True game=`"$resolvedGame`" port=$Port moono=$(-not $NoMoono)"
    Show-HostingGuide
}

function Start-ListenHost {
    Assert-GameClosed
    $resolvedGame = Resolve-GameDirectory -ExplicitDir $GameDir
    if (-not (Test-Path -LiteralPath (Join-Path $ModInstallDir 'ONI_Together.dll'))) {
        Invoke-ListenSetup
    }

    $gameExe = Join-Path $resolvedGame 'OxygenNotIncluded.exe'
    $env:SteamAppId = '457140'
    if (-not $NoMoono -and (Test-Path -LiteralPath $MoonoExePath)) {
        Write-MpSafeMoonoSettings
        # 关键：传入 `-- "<GameDir>\OxygenNotIncluded.exe"` 触发 SteamCommand 模式，避免 90s SteamClient 等待。
        Start-Process -FilePath $MoonoExePath -ArgumentList @('--', "`"$gameExe`"") -WorkingDirectory $resolvedGame
        Write-Output "LAUNCHED=Moono exe=`"$MoonoExePath`" game=`"$gameExe`""
        Write-Host "[OK] 已通过 OniMoono 启动缺氧（已避开 90 秒 SteamClient 等待）。" -ForegroundColor Green
    } else {
        if (-not $NoMoono) {
            Write-Warning '未检测到 OniMoono，回退至原版 Unity Mono 启动（如需安装 Moono，请先执行 -Mode install-moono）。'
        }
        Start-Process -FilePath $gameExe -WorkingDirectory $resolvedGame
        Write-Output "LAUNCHED=VanillaMono exe=`"$gameExe`""
        Write-Host '[OK] 已通过原版 Unity Mono 启动缺氧。' -ForegroundColor Green
    }
    Show-HostingGuide
}

function Show-ListenStatus {
    Write-Host '=== ONI Together 房主模式状态 ===' -ForegroundColor Cyan
    Write-Output "MOD_STATIC_ID=$ModStaticId"
    Write-Output "GAME_DIR=$(try { Resolve-GameDirectory -ExplicitDir $GameDir } catch { 'not_found' })"
    $dll = Join-Path $ModInstallDir 'ONI_Together.dll'
    if (Test-Path -LiteralPath $dll) {
        $h = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash.ToLowerInvariant()
        Write-Output "MOD_DLL_SHA256=$h ($(if ($h -eq $ExpectedDllSha256) { 'OK' } else { 'MISMATCH' }))"
    } else {
        Write-Output 'MOD_DLL_SHA256=not_installed'
    }
    Write-Output "MOONO_INSTALLED=$(Test-Path -LiteralPath $MoonoExePath) path=$MoonoExePath"
    if (Test-Path -LiteralPath $MoonoSettingsPath) {
        try {
            $sj = Get-Content -LiteralPath $MoonoSettingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
            $gt = Get-JsonPropValue $sj 'gameTweaks'
            $bad = @()
            foreach ($k in $MpSafeFalseTweaks) {
                $val = Get-JsonPropValue $gt $k $null
                if ($val -ne $false) { $bad += "$k=$val" }
            }
            $sb = Get-JsonPropValue $sj 'sandbox' $null
            if ($sb -ne 'off') { $bad += "sandbox=$sb" }
            Write-Output "MOONO_SETTINGS=$(if ($bad.Count -eq 0) { 'MP_SAFE_OK' } else { 'DRIFT:' + ($bad -join ',') })"
        } catch {
            Write-Output 'MOONO_SETTINGS=INVALID_JSON'
        }
    } else {
        Write-Output 'MOONO_SETTINGS=missing'
    }
    if (Test-Path -LiteralPath $ModsJsonPath) {
        try {
            $mj = Get-Content -LiteralPath $ModsJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($m in @($mj.mods | Where-Object { (Get-JsonPropValue $_ 'enabled' $false) })) {
                $lbl = Get-JsonPropValue $m 'label'
                Write-Output "ENABLED_MOD=$(Get-JsonPropValue $m 'staticID') | $(Get-JsonPropValue $lbl 'id') [platform=$(Get-JsonPropValue $lbl 'distribution_platform')]"
            }
        } catch {
            Write-Output 'MODS_JSON=INVALID_JSON'
        }
    }
}

function Restore-OriginalState {
    Assert-GameClosed
    if (Test-Path -LiteralPath $ModsJsonBackup) {
        Copy-Item -LiteralPath $ModsJsonBackup -Destination $ModsJsonPath -Force
        Write-Output 'RESTORED_MODS_JSON=True'
    }
    if (Test-Path -LiteralPath $MoonoSettingsBackup) {
        Copy-Item -LiteralPath $MoonoSettingsBackup -Destination $MoonoSettingsPath -Force
        Write-Output 'RESTORED_MOONO_SETTINGS=True'
    }
    Get-NetFirewallRule -DisplayName "$FirewallRulePrefix*" -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
    if ($RemoveMoono -and (Test-Path -LiteralPath $MoonoPlayerDir)) {
        Remove-Item -LiteralPath $MoonoPlayerDir -Recurse -Force
        Write-Output "REMOVED_MOONO=$MoonoPlayerDir"
        Write-Host '[提醒] 若曾在 Steam 设置启动选项，请手动清空 缺氧 -> 属性 -> 启动选项。' -ForegroundColor Yellow
    }
    Write-Host '[OK] 已恢复备份配置。' -ForegroundColor Green
}

function Show-InteractiveMenu {
    while ($true) {
        Write-Host ''
        Write-Host '================================================' -ForegroundColor Cyan
        Write-Host "  ONI Together 房主模式向导 (Protocol $ProtocolVersion)" -ForegroundColor Cyan
        Write-Host '================================================' -ForegroundColor Cyan
        Write-Host '  1. 首次安装（纯净 Mod + 官方 Moono + 联机安全配置）'
        Write-Host '  2. 启动缺氧（Moono 加速，避开 90 秒等待）'
        Write-Host '  3. 启动缺氧（原版 Unity Mono）'
        Write-Host '  4. 更新本地 Mod 到当前套件版本（保留配置与认领身份）'
        Write-Host '  5. 查看当前状态'
        Write-Host '  6. 恢复安装前备份（mods.json / settings.json）'
        Write-Host '  0. 退出'
        Write-Host ''
        $choice = Read-Host '请输入选项编号'
        try {
            switch ($choice.Trim()) {
                '1' {
                    $fw = Read-Host '若需局域网/直连 IP 开房，是否放行 UDP 8090 / TCP 8091 防火墙？(y/N)'
                    if ($fw -match '^[Yy]') { $script:ConfigureFirewall = $true }
                    Invoke-ListenSetup
                }
                '2' { $script:NoMoono = $false; Start-ListenHost }
                '3' { $script:NoMoono = $true; Start-ListenHost }
                '4' {
                    Assert-GameClosed
                    Install-CleanMod -AllowMismatch:$Force
                    Update-UserModsJson
                }
                '5' { Show-ListenStatus }
                '6' {
                    $rm = Read-Host '是否同时移除本地 OniMoono？(y/N)'
                    if ($rm -match '^[Yy]') { $script:RemoveMoono = $true }
                    Restore-OriginalState
                }
                '0' { return }
                default { Write-Warning '无效选项，请输入 0-6。' }
            }
        } catch {
            Write-Host "[错误] $($_.Exception.Message)" -ForegroundColor Red
        }
    }
}

switch ($Mode) {
    'menu'          { Show-InteractiveMenu }
    'setup'         { Invoke-ListenSetup }
    'launch'        { Start-ListenHost }
    'update' {
        Assert-GameClosed
        Install-CleanMod -AllowMismatch:$Force
        Update-UserModsJson
    }
    'status'        { Show-ListenStatus }
    'install-moono' { Assert-GameClosed; Install-OfficialMoono }
    'restore'       { Restore-OriginalState }
}

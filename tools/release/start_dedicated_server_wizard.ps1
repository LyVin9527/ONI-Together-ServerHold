<#
.SYNOPSIS
    ONI Together (Protocol 39) Windows 一键专用服务器部署与启动向导。
.DESCRIPTION
    仅安装与启用纯净版 ONI_Together_dev（不含任何第三方 QoL Mod，不含 .pdb）。
    支持官方未修改版 oni-moono v2026.12.04.01（自动下载或通过 -MoonoZip 离线校验），
    自动写入 8 项联机安全 gameTweaks=false 与 sandbox=off（UTF-8 无 BOM），
    也支持 -NoMoono 原版 Unity Mono 运行时（两者跨运行时互通）。
    既可双击「一键启动-专用服务器.bat」交互运行，也可传参供 AI Agent 非交互调用。

.EXAMPLE
    .\start_dedicated_server_wizard.ps1 -Mode setup -AutoNew -Homes 6 -Port 7777 -ConfigureFirewall
.EXAMPLE
    .\start_dedicated_server_wizard.ps1 -Mode start -ServerDir "C:\DedicatedServer\ONI"
.EXAMPLE
    .\start_dedicated_server_wizard.ps1 -Mode stop -ServerDir "C:\DedicatedServer\ONI"
.EXAMPLE
    .\start_dedicated_server_wizard.ps1 -Mode status -ServerDir "C:\DedicatedServer\ONI"
.EXAMPLE
    .\start_dedicated_server_wizard.ps1 -Mode install-moono -MoonoZip ".\oni-moono\oni-moono-2026.12.04.01-windows-x64.zip"
#>
[CmdletBinding()]
param(
    [ValidateSet('menu', 'setup', 'start', 'stop', 'status', 'install-moono', 'update')]
    [string]$Mode = 'menu',

    [string]$GameDir = '',
    [string]$ServerDir = '',
    [string]$SaveName = '',
    [int]$Port = 7777,
    [int]$MaxPlayers = 8,
    [string]$ServerName = 'ONI Together Dedicated Server',
    [string]$Password = '',
    [switch]$NoMoono,
    [string]$MoonoZip = '',
    [switch]$WithWebPanel,
    [switch]$LanWebPanel,
    [switch]$AutoNew,
    [ValidateSet(2, 3, 4, 5, 6, 8, 12)]
    [int]$Homes = 6,
    [int]$Seed = 0,
    [string]$ClusterId = '',
    [switch]$ConfigureFirewall,
    [switch]$CreateShortcut,
    [switch]$Force,
    [string]$ModSource = '',
    [int]$StopGraceSec = 45,
    [switch]$NoWatchdog,
    [string]$GcMode = 'low-memory'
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
$FirewallRulePrefix  = 'ONI Together Dedicated Server'
$DefaultWebPanelPort = 18080
$DefaultBridgePort   = 18081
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

$script:PortWasBound       = $PSBoundParameters.ContainsKey('Port')
$script:ServerNameWasBound = $PSBoundParameters.ContainsKey('ServerName')
$script:PasswordWasBound   = $PSBoundParameters.ContainsKey('Password')
$script:NoMoonoWasBound    = $PSBoundParameters.ContainsKey('NoMoono')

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
if ($MaxPlayers -lt 1 -or $MaxPlayers -gt 64) {
    throw "MaxPlayers 必须在 1..64 范围内，当前值：$MaxPlayers"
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

function Format-WinArg {
    param([string]$Arg)
    if ($null -eq $Arg -or $Arg.Length -eq 0) { return '""' }
    if ($Arg -notmatch '[\s"]') { return $Arg }
    $escaped = [System.Text.RegularExpressions.Regex]::Replace($Arg, '(\\*)"', '$1$1\"')
    $escaped = [System.Text.RegularExpressions.Regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

function Resolve-ServerDirectory {
    param([string]$ExplicitDir)
    $dir = $ExplicitDir
    if ([string]::IsNullOrWhiteSpace($dir)) {
        $dir = Join-Path $env:LOCALAPPDATA 'ONI_Together_DedicatedServer'
    }
    $full = [System.IO.Path]::GetFullPath($dir)
    $docs = [Environment]::GetFolderPath('MyDocuments')
    if (-not [string]::IsNullOrWhiteSpace($docs)) {
        $personalKlei = [System.IO.Path]::GetFullPath((Join-Path $docs 'Klei\OxygenNotIncluded'))
        if ($full.Equals($personalKlei, [System.StringComparison]::OrdinalIgnoreCase) -or
            $full.StartsWith($personalKlei + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "安全保护：禁止将个人存档目录 '$personalKlei' 用作专用服务器 --run-home！请指定独立目录。"
        }
    }
    return $full
}

function Resolve-GameDirectory {
    param([string]$ExplicitDir)
    if (-not [string]::IsNullOrWhiteSpace($ExplicitDir)) {
        $full = [System.IO.Path]::GetFullPath($ExplicitDir)
        if (-not (Test-Path -LiteralPath (Join-Path $full 'OxygenNotIncluded_Data\Managed'))) {
            throw "指定的 -GameDir 不是有效的缺氧安装目录（缺少 OxygenNotIncluded_Data\Managed）：$full"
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
            Write-Warning "DLL SHA-256 与基线不一致（已因 -Force 继续）：$hash (预期 $ExpectedDllSha256)"
            return $hash
        }
        throw "ONI_Together.dll SHA-256 校验失败：$hash`n预期值：$ExpectedDllSha256`n请确认文件未损坏，或使用新构建并加 -Force。"
    }
    return $hash
}

function Install-CleanModFolder {
    param([string]$SourceDir, [string]$TargetDir, [switch]$AllowMismatch)
    $srcDll = Join-Path $SourceDir 'ONI_Together.dll'
    $null = Test-ModDllSha256 -DllPath $srcDll -AllowMismatch:$AllowMismatch

    if (Test-Path -LiteralPath $TargetDir) {
        Remove-Item -LiteralPath $TargetDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null

    $srcFull = [System.IO.Path]::GetFullPath($SourceDir).TrimEnd('\')
    foreach ($file in (Get-ChildItem -LiteralPath $srcFull -Recurse -File)) {
        $ext = $file.Extension.ToLowerInvariant()
        if ($ForbiddenCopySuffixes -contains $ext -or $file.Name.EndsWith('.afphoto~lock~', [System.StringComparison]::OrdinalIgnoreCase)) {
            continue
        }
        $rel = $file.FullName.Substring($srcFull.Length + 1)
        $destFile = Join-Path $TargetDir $rel
        $destParent = Split-Path -Parent $destFile
        if (-not (Test-Path -LiteralPath $destParent)) {
            New-Item -ItemType Directory -Path $destParent -Force | Out-Null
        }
        Copy-Item -LiteralPath $file.FullName -Destination $destFile -Force
    }

    $installedHash = Test-ModDllSha256 -DllPath (Join-Path $TargetDir 'ONI_Together.dll') -AllowMismatch:$AllowMismatch
    Write-Host "[OK] 已安装纯净 Mod -> $TargetDir" -ForegroundColor Green
    Write-Output "MOD_INSTALLED=$TargetDir"
    Write-Output "MOD_DLL_SHA256=$installedHash"
}

function Write-DedicatedModsJson {
    param([string]$KleiDir, [bool]$IsolatedProfile)
    $modsDir = Join-Path $KleiDir 'mods'
    $modsJsonPath = Join-Path $modsDir 'mods.json'
    New-Item -ItemType Directory -Path $modsDir -Force | Out-Null

    $entry = [ordered]@{
        label = [ordered]@{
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

    if ($IsolatedProfile) {
        # 隔离专用服务器：只启用纯净版 ONI_Together_dev，绝不混入任何第三方 Mod。
        $json = [ordered]@{
            version              = 1
            mods                 = @($entry)
            mod_load_in_progress = $false
        }
        Write-Utf8NoBomFile -Path $modsJsonPath -Content (($json | ConvertTo-Json -Depth 12) + "`n")
        Write-Output "MODS_JSON_OK=$modsJsonPath (isolated, only ONI_Together_dev)"
        return
    }

    # 非隔离原版 Mono 模式：先备份原有 mods.json，仅确保 ONI_Together_dev 启用且不破坏无关项。
    if (Test-Path -LiteralPath $modsJsonPath) {
        $backupPath = "$modsJsonPath.oni_together.bak"
        if (-not (Test-Path -LiteralPath $backupPath)) {
            Copy-Item -LiteralPath $modsJsonPath -Destination $backupPath -Force
            Write-Host "[备份] 原有 mods.json -> $backupPath"
        }
        $parsed = Get-Content -LiteralPath $modsJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $list = New-Object System.Collections.Generic.List[object]
        $found = $false
        foreach ($m in @($parsed.mods)) {
            if ($m.label.id -eq $ModFolderName -and [int]$m.label.distribution_platform -eq 4) {
                $m.enabled = $true
                $m.enabledForDlc = @('', 'EXPANSION1_ID')
                $m.crash_count = 0
                $m.staticID = $ModStaticId
                $m.label.title = $ModDisplayTitle
                $found = $true
            } elseif ($m.enabled -and ($m.staticID -in @('ONI_Together', $ModStaticId))) {
                Write-Warning "检测到另一个已启用的联机 Mod（staticID=$($m.staticID), id=$($m.label.id)），请勿与 $ModStaticId 同时启用！"
            }
            $list.Add($m)
        }
        if (-not $found) {
            $list.Add([pscustomobject]$entry)
        }
        $parsed.mods = $list.ToArray()
        $parsed.mod_load_in_progress = $false
        Write-Utf8NoBomFile -Path $modsJsonPath -Content (($parsed | ConvertTo-Json -Depth 20) + "`n")
    } else {
        $json = [ordered]@{
            version              = 1
            mods                 = @($entry)
            mod_load_in_progress = $false
        }
        Write-Utf8NoBomFile -Path $modsJsonPath -Content (($json | ConvertTo-Json -Depth 12) + "`n")
    }
    Write-Output "MODS_JSON_OK=$modsJsonPath"
}

function Write-MpSafeMoonoSettings {
    param([string]$SettingsPath, [string]$BackupDir)
    $parent = Split-Path -Parent $SettingsPath
    New-Item -ItemType Directory -Path $parent -Force | Out-Null

    $obj = [ordered]@{}
    if (Test-Path -LiteralPath $SettingsPath) {
        if (-not [string]::IsNullOrWhiteSpace($BackupDir)) {
            New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null
            $backupFile = Join-Path $BackupDir 'moono-settings.json.original'
            if (-not (Test-Path -LiteralPath $backupFile)) {
                Copy-Item -LiteralPath $SettingsPath -Destination $backupFile -Force
            }
        }
        try {
            $parsed = Get-Content -LiteralPath $SettingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($prop in $parsed.PSObject.Properties) {
                $obj[$prop.Name] = $prop.Value
            }
        } catch {
            Write-Warning "现有 settings.json 无法解析，将重置为联机安全配置：$SettingsPath"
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

    Write-Utf8NoBomFile -Path $SettingsPath -Content (($obj | ConvertTo-Json -Depth 12) + "`n")
    Write-Output "MOONO_SETTINGS_OK=$SettingsPath"
}

function Get-MoonoSettingsPath {
    param([string]$IsolatedServerDir)
    if (-not [string]::IsNullOrWhiteSpace($IsolatedServerDir)) {
        return Join-Path $IsolatedServerDir 'AppData\LocalLow\Klei\Oxygen Not Included\oni-moono\settings.json'
    }
    return Join-Path $env:USERPROFILE 'AppData\LocalLow\Klei\Oxygen Not Included\oni-moono\settings.json'
}

function Test-MoonoDedicatedFork {
    param([string]$ExePath)
    if ([string]::IsNullOrWhiteSpace($ExePath) -or -not (Test-Path -LiteralPath $ExePath)) {
        return $false
    }
    $dllPath = Join-Path (Split-Path -Parent $ExePath) 'OniMoono.dll'
    if (-not (Test-Path -LiteralPath $dllPath)) {
        return $false
    }
    $bytes = [System.IO.File]::ReadAllBytes($dllPath)
    $ascii = [System.Text.Encoding]::ASCII.GetString($bytes)
    return $ascii.Contains('DedicatedServerRuntime')
}

function Resolve-OrDownloadMoonoZip {
    param([string]$ExplicitZip)
    $localCandidates = @()
    if (-not [string]::IsNullOrWhiteSpace($ExplicitZip)) { $localCandidates += $ExplicitZip }
    $localCandidates += (Join-Path $KitRoot "oni-moono\$MoonoZipFileName")
    $localCandidates += (Join-Path $KitRoot $MoonoZipFileName)

    foreach ($cand in $localCandidates) {
        if (-not [string]::IsNullOrWhiteSpace($cand) -and (Test-Path -LiteralPath $cand)) {
            $full = [System.IO.Path]::GetFullPath($cand)
            $hash = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($hash -ne $ExpectedMoonoSha256) {
                throw "本地 Moono 压缩包 SHA-256 不匹配：$hash`n文件：$full`n预期：$ExpectedMoonoSha256"
            }
            Write-Host "[OK] 使用本地官方 Moono 压缩包（SHA-256 校验通过）：$full" -ForegroundColor Green
            return [pscustomobject]@{ Path = $full; Temp = $false }
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($ExplicitZip)) {
        throw "指定的 -MoonoZip 不存在：$ExplicitZip"
    }

    $cacheDir = Join-Path $MoonoRoot 'cache'
    New-Item -ItemType Directory -Path $cacheDir -Force | Out-Null
    $cachedZip = Join-Path $cacheDir $MoonoZipFileName
    if (Test-Path -LiteralPath $cachedZip) {
        $cachedHash = (Get-FileHash -LiteralPath $cachedZip -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($cachedHash -eq $ExpectedMoonoSha256) {
            Write-Host "[OK] 命中本地缓存的官方 Moono 压缩包（SHA-256 校验通过）" -ForegroundColor Green
            return [pscustomobject]@{ Path = $cachedZip; Temp = $false }
        }
        Remove-Item -LiteralPath $cachedZip -Force
    }

    Write-Host "[下载] 正在从官方 GitHub Release 获取未修改版 oni-moono v$MoonoVersion ..." -ForegroundColor Cyan
    Write-Host "       $MoonoDownloadUrl"
    Write-Host "       （注：oni-moono 版权归 tigin-backwards 所有，脚本仅直接从官方源下载并校验 SHA-256）"
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $tmpZip = "$cachedZip.download"
    if (Test-Path -LiteralPath $tmpZip) { Remove-Item -LiteralPath $tmpZip -Force }
    try {
        Invoke-WebRequest -Uri $MoonoDownloadUrl -OutFile $tmpZip -UseBasicParsing -TimeoutSec 300
    } catch {
        if (Test-Path -LiteralPath $tmpZip) { Remove-Item -LiteralPath $tmpZip -Force }
        throw "下载官方 oni-moono 失败：$($_.Exception.Message)`n可手动下载并放入 oni-moono\$MoonoZipFileName 或使用 -MoonoZip / -NoMoono。"
    }
    $dlHash = (Get-FileHash -LiteralPath $tmpZip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($dlHash -ne $ExpectedMoonoSha256) {
        Remove-Item -LiteralPath $tmpZip -Force
        throw "下载的 oni-moono SHA-256 校验失败：$dlHash (预期 $ExpectedMoonoSha256)"
    }
    Move-Item -LiteralPath $tmpZip -Destination $cachedZip -Force
    Write-Host "[OK] 官方 oni-moono v$MoonoVersion 下载并校验完成！" -ForegroundColor Green
    return [pscustomobject]@{ Path = $cachedZip; Temp = $false }
}

function Install-OfficialMoono {
    param([string]$ExplicitZip, [string]$IsolatedServerDir)
    $zipInfo = Resolve-OrDownloadMoonoZip -ExplicitZip $ExplicitZip
    $staging = Join-Path $MoonoRoot '.staging_extract'
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
    Expand-Archive -LiteralPath $zipInfo.Path -DestinationPath $staging -Force

    $exeItem = Get-ChildItem -LiteralPath $staging -Filter 'OniMoono.exe' -Recurse | Select-Object -First 1
    if ($null -eq $exeItem) {
        Remove-Item -LiteralPath $staging -Recurse -Force
        throw "压缩包中未找到 OniMoono.exe：$($zipInfo.Path)"
    }
    $srcPlayer = $exeItem.Directory.FullName

    if (Test-Path -LiteralPath $MoonoPlayerDir) {
        $running = @(Get-Process -Name 'OniMoono' -ErrorAction SilentlyContinue | Where-Object {
            try { $_.Path -and $_.Path.StartsWith($MoonoPlayerDir, [System.StringComparison]::OrdinalIgnoreCase) } catch { $false }
        })
        if ($running.Count -gt 0) {
            Remove-Item -LiteralPath $staging -Recurse -Force
            throw '检测到当前安装目录下的 OniMoono.exe 正在运行，请先安全停服/退出游戏后再更新 Moono。'
        }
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

    if (-not (Test-Path -LiteralPath $MoonoExePath)) {
        throw "Moono 安装失败，未找到：$MoonoExePath"
    }
    Write-Output "MOONO_INSTALLED=$MoonoExePath (v$MoonoVersion, sha256 ok)"

    $backupDir = Join-Path $MoonoRoot 'backup'
    Write-MpSafeMoonoSettings -SettingsPath (Get-MoonoSettingsPath -IsolatedServerDir '') -BackupDir $backupDir
    if (-not [string]::IsNullOrWhiteSpace($IsolatedServerDir)) {
        Write-MpSafeMoonoSettings -SettingsPath (Get-MoonoSettingsPath -IsolatedServerDir $IsolatedServerDir) -BackupDir (Join-Path $IsolatedServerDir 'backup')
    }
}

function Get-ClusterIdForHomes {
    param([int]$HomeCount, [string]$ExplicitCluster)
    if (-not [string]::IsNullOrWhiteSpace($ExplicitCluster)) { return $ExplicitCluster.Trim() }
    switch ($HomeCount) {
        6       { return 'clusters/OniTogetherSharedUniverse' }
        8       { return 'clusters/OniTogetherSharedUniverse24Classic' }
        12      { return 'clusters/OniTogetherSharedUniverseLarge' }
        default { return "clusters/OniTogetherSharedUniverseH$HomeCount" }
    }
}

function Write-DedicatedServerJson {
    param([string]$TargetServerDir)
    $cfgPath = Join-Path $TargetServerDir 'dedicated_server.json'
    $cfg = [ordered]@{
        SavePath                     = ''
        AutoLoadLatestSave           = $true
        AutoStartHost                = $true
        Port                         = $Port
        MaxPlayers                   = $MaxPlayers
        ServerName                   = $ServerName
        Password                     = $Password
        ActiveFrameRate              = 64
        IdleFrameRate                = 12
        HotJoinEnabled               = $true
        HotJoinMaxBufferBytes        = 25165824
        HotJoinMaxSeconds            = 180
        SpeedPolicy                  = 'MinActiveRunning'
        LockedSpeed                  = 0
        AdminPlayerKeys              = @()
        AutoSaveIntervalMinutes      = 10
        BackupIntervalMinutes        = 30
        BackupKeepCount              = 24
        BandwidthCapBytesPerSecTotal = 512000
        TcpTransferMaxBytesPerSecond = 393216
        LoadingClientTimeoutSeconds  = 390
        ExternalAddress              = ''
        EnableHeadlessPatches        = $true
    }

    if (Test-Path -LiteralPath $cfgPath) {
        try {
            $existing = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($prop in $existing.PSObject.Properties) {
                $cfg[$prop.Name] = $prop.Value
            }
        } catch {
            $badPath = "$cfgPath.bad-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
            try {
                Move-Item -LiteralPath $cfgPath -Destination $badPath -Force
                Write-Warning "现有 dedicated_server.json 无法解析，已保留为 $badPath 并重新生成：$cfgPath"
            } catch {
                Write-Warning "现有 dedicated_server.json 无法解析，保留失败（$($_.Exception.Message)），已中止覆盖：$cfgPath"
                throw
            }
        }
    }

    $cfg['Port'] = $Port
    $cfg['MaxPlayers'] = $MaxPlayers
    if ($script:ServerNameWasBound -and -not [string]::IsNullOrWhiteSpace($ServerName)) {
        $cfg['ServerName'] = $ServerName
    }
    if ($script:PasswordWasBound) {
        $cfg['Password'] = $Password
    }
    if (-not [string]::IsNullOrWhiteSpace($SaveName)) {
        $cfg['SavePath'] = $SaveName.Trim()
        $cfg['AutoLoadLatestSave'] = $false
    } elseif ($AutoNew) {
        $cfg['SavePath'] = 'SharedGalaxy'
        $cfg['AutoLoadLatestSave'] = $true
    }

    Write-Utf8NoBomFile -Path $cfgPath -Content (($cfg | ConvertTo-Json -Depth 10) + "`n")
    Write-Output "DEDICATED_CONFIG_OK=$cfgPath"
}

function Write-WebPanelConfigIfRequested {
    param([string]$TargetServerDir, [string]$ResolvedGameDir)
    if (-not $WithWebPanel) { return }
    $panelDataDir = Join-Path $TargetServerDir 'panel-data'
    New-Item -ItemType Directory -Path $panelDataDir -Force | Out-Null
    $panelCfgPath = Join-Path $panelDataDir 'panel_config.json'

    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $secretBuf = New-Object byte[] 32
    $tokenBuf = New-Object byte[] 24
    $rng.GetBytes($secretBuf)
    $rng.GetBytes($tokenBuf)
    $rng.Dispose()
    $sessionSecret = ([BitConverter]::ToString($secretBuf) -replace '-', '').ToLowerInvariant()
    $bridgeToken = ([BitConverter]::ToString($tokenBuf) -replace '-', '').ToLowerInvariant()

    $bindHost = if ($LanWebPanel) { '0.0.0.0' } else { '127.0.0.1' }
    $panelCfg = [ordered]@{
        host             = $bindHost
        port             = $DefaultWebPanelPort
        passwordSalt     = ''
        passwordHash     = ''
        passwordVersion  = 1
        sessionSecret    = $sessionSecret
        sessionTtlHours  = 72
        moonoExe         = $MoonoExePath
        gameDir          = $ResolvedGameDir
        serverRunHome    = $TargetServerDir
        gamePort         = $Port
        bridgePort       = $DefaultBridgePort
        bridgeToken      = $bridgeToken
        defaultMaxPlayers = $MaxPlayers
        lanAddress       = ''
        tailscaleAddress = ''
        protocolVersion  = $ProtocolVersion
        gcMode           = $GcMode
    }

    if (Test-Path -LiteralPath $panelCfgPath) {
        try {
            $existing = Get-Content -LiteralPath $panelCfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($prop in $existing.PSObject.Properties) {
                $panelCfg[$prop.Name] = $prop.Value
            }
            $panelCfg['host'] = $bindHost
            $panelCfg['gamePort'] = $Port
            $panelCfg['bridgePort'] = $DefaultBridgePort
            $panelCfg['serverRunHome'] = $TargetServerDir
            $panelCfg['gameDir'] = $ResolvedGameDir
            $panelCfg['moonoExe'] = $MoonoExePath
        } catch {
            Write-Warning "现有 panel_config.json 无法解析，将重新生成：$panelCfgPath"
        }
    }

    Write-Utf8NoBomFile -Path $panelCfgPath -Content (($panelCfg | ConvertTo-Json -Depth 10) + "`n")
    Write-Output "WEB_PANEL_CONFIG_OK=$panelCfgPath host=$bindHost port=$DefaultWebPanelPort bridge=127.0.0.1:$DefaultBridgePort"
    Write-Host "[提示] Web 看板默认仅监听 $bindHost`:$DefaultWebPanelPort；内部桥接 127.0.0.1:$DefaultBridgePort 严禁映射公网！" -ForegroundColor Yellow
}

function Add-ServerFirewallRules {
    if (-not $ConfigureFirewall) { return }
    $rules = @(
        @{ Name = "$FirewallRulePrefix UDP $Port"; Protocol = 'UDP'; LocalPort = $Port },
        @{ Name = "$FirewallRulePrefix TCP $($Port + 1)"; Protocol = 'TCP'; LocalPort = ($Port + 1) }
    )
    if ($WithWebPanel -and $LanWebPanel) {
        $rules += @{ Name = "$FirewallRulePrefix WebPanel TCP $DefaultWebPanelPort"; Protocol = 'TCP'; LocalPort = $DefaultWebPanelPort }
    }
    foreach ($r in $rules) {
        if (Get-NetFirewallRule -DisplayName $r.Name -ErrorAction SilentlyContinue) {
            Write-Output "FIREWALL_EXISTS=$($r.Protocol)/$($r.LocalPort)"
            continue
        }
        try {
            New-NetFirewallRule -DisplayName $r.Name -Direction Inbound -Protocol $r.Protocol -LocalPort $r.LocalPort -Action Allow -Profile Any | Out-Null
            Write-Host "[OK] 已添加防火墙入站规则：$($r.Protocol) $($r.LocalPort)" -ForegroundColor Green
            Write-Output "FIREWALL_ADDED=$($r.Protocol)/$($r.LocalPort)"
        } catch {
            Write-Warning "添加防火墙规则失败（$($r.Protocol)/$($r.LocalPort)）：请以管理员身份重新运行脚本，或手动放行。"
        }
    }
}

function New-DesktopShortcutForBat {
    $batPath = Join-Path $KitRoot '一键启动-专用服务器.bat'
    if (-not (Test-Path -LiteralPath $batPath)) {
        Write-Warning "未找到批处理入口：$batPath"
        return
    }
    $desktop = [Environment]::GetFolderPath('Desktop')
    $lnkPath = Join-Path $desktop 'ONI Together 专用服务器.lnk'
    $shell = New-Object -ComObject WScript.Shell
    $sc = $shell.CreateShortcut($lnkPath)
    $sc.TargetPath = $batPath
    $sc.WorkingDirectory = $KitRoot
    $sc.Description = '启动 ONI Together 专用服务器向导'
    $sc.Save()
    Write-Host "[OK] 已创建桌面快捷方式：$lnkPath" -ForegroundColor Green
    Write-Output "SHORTCUT_OK=$lnkPath"
}

function Get-TrackedServerProcess {
    param([string]$TargetServerDir)
    $pidFile = Join-Path $TargetServerDir 'server.pid'
    if (-not (Test-Path -LiteralPath $pidFile)) { return $null }
    $raw = (Get-Content -LiteralPath $pidFile -Raw -ErrorAction SilentlyContinue)
    if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
    $pidVal = 0
    if (-not [int]::TryParse($raw.Trim(), [ref]$pidVal) -or $pidVal -le 0) { return $null }
    try {
        $proc = Get-Process -Id $pidVal -ErrorAction Stop
        if ($proc.ProcessName -in @('OniMoono', 'OxygenNotIncluded')) {
            return $proc
        }
    } catch { }
    return $null
}

function Send-ControlCommand {
    param([string]$TargetServerDir, [string]$Command)
    $controlDir = Join-Path $TargetServerDir 'control'
    New-Item -ItemType Directory -Path $controlDir -Force | Out-Null
    $cmdPath = Join-Path $controlDir 'cmd.txt'
    Write-Utf8NoBomFile -Path $cmdPath -Content ($Command.Trim() + "`n")
}

function Stop-DedicatedServerGracefully {
    param([string]$TargetServerDir, [int]$TimeoutSec)
    $proc = Get-TrackedServerProcess -TargetServerDir $TargetServerDir
    if ($null -eq $proc -or $proc.HasExited) {
        Write-Host '[状态] 未发现正在运行的受管专用服务器进程。'
        Write-Output 'SERVER_STOPPED=already_stopped'
        return
    }
    Write-Host "[停服] 正在向 PID $($proc.Id) 发送 /save ..." -ForegroundColor Cyan
    try {
        Send-ControlCommand -TargetServerDir $TargetServerDir -Command '/save'
        Start-Sleep -Seconds 3
    } catch {
        Write-Warning "写入 /save 失败：$($_.Exception.Message)"
    }
    Write-Host "[停服] 正在发送 /stop，最多等待 ${TimeoutSec}s 保存并退出..." -ForegroundColor Cyan
    try {
        Send-ControlCommand -TargetServerDir $TargetServerDir -Command '/stop'
    } catch {
        Write-Warning "写入 /stop 失败：$($_.Exception.Message)"
    }
    $deadline = (Get-Date).AddSeconds([Math]::Max(5, $TimeoutSec))
    while (-not $proc.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
    }
    if (-not $proc.HasExited) {
        Write-Warning "PID $($proc.Id) 在 ${TimeoutSec}s 内未退出，请手动检查 logs/；脚本未强制杀死进程以防丢档。"
        Write-Output "SERVER_STOPPED=timeout pid=$($proc.Id)"
        return
    }
    $pidFile = Join-Path $TargetServerDir 'server.pid'
    if (Test-Path -LiteralPath $pidFile) { Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue }
    Write-Host "[OK] 专用服务器已安全保存并退出（ExitCode=$($proc.ExitCode)）。" -ForegroundColor Green
    Write-Output "SERVER_STOPPED=clean exit_code=$($proc.ExitCode)"
}

function Invoke-DedicatedSetup {
    $resolvedGame = Resolve-GameDirectory -ExplicitDir $GameDir
    $resolvedServer = Resolve-ServerDirectory -ExplicitDir $ServerDir
    $resolvedModSrc = Resolve-ModSourceDirectory -ExplicitDir $ModSource
    New-Item -ItemType Directory -Path $resolvedServer -Force | Out-Null

    Write-Host "=== ONI Together 专用服务器部署 (Protocol $ProtocolVersion) ===" -ForegroundColor Cyan
    Write-Host "  Mod ID     : $ModStaticId（设置与 player_key.txt 保持在 mods/config/ONI_Together/，无需迁移）"
    Write-Host "  游戏目录   : $resolvedGame"
    Write-Host "  服务器目录 : $resolvedServer"
    Write-Host "  游戏端口   : UDP $Port / TCP $($Port + 1)"
    if ($Port -eq 7777) {
        Write-Host "  [提示] 默认端口为 7777/7778；若搭配 tools/web-panel（默认 gamePort=7877），请传 -Port 7877 或在面板配置中改为 7777。" -ForegroundColor DarkGray
    }

    if (-not $NoMoono) {
        Install-OfficialMoono -ExplicitZip $MoonoZip -IsolatedServerDir $resolvedServer
        $kleiDir = Join-Path $resolvedServer 'Documents\Klei\OxygenNotIncluded'
        $modTarget = Join-Path $kleiDir "mods\Dev\$ModFolderName"
        Install-CleanModFolder -SourceDir $resolvedModSrc -TargetDir $modTarget -AllowMismatch:$Force
        Write-DedicatedModsJson -KleiDir $kleiDir -IsolatedProfile $true
    } else {
        Write-Host '[模式] -NoMoono：使用原版 Unity Mono 运行时（不支持 --run-home 目录隔离，使用个人 Klei Mods 目录）。' -ForegroundColor Yellow
        $kleiDir = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Klei\OxygenNotIncluded'
        $modTarget = Join-Path $kleiDir "mods\Dev\$ModFolderName"
        Install-CleanModFolder -SourceDir $resolvedModSrc -TargetDir $modTarget -AllowMismatch:$Force
        Write-DedicatedModsJson -KleiDir $kleiDir -IsolatedProfile $false
    }

    Write-DedicatedServerJson -TargetServerDir $resolvedServer
    Write-WebPanelConfigIfRequested -TargetServerDir $resolvedServer -ResolvedGameDir $resolvedGame
    Add-ServerFirewallRules
    if ($CreateShortcut) { New-DesktopShortcutForBat }

    $meta = [ordered]@{
        gameDir = $resolvedGame
        port    = $Port
        noMoono = [bool]$NoMoono
        homes   = $Homes
    }
    Write-Utf8NoBomFile -Path (Join-Path $resolvedServer 'launcher_state.json') -Content (($meta | ConvertTo-Json -Depth 5) + "`n")
    Write-Output "SETUP_OK=True server_dir=`"$resolvedServer`" game_dir=`"$resolvedGame`" port=$Port moono=$(-not $NoMoono)"
    Write-Host ''
    Write-Host '[完成] 部署成功！接下来可运行：' -ForegroundColor Green
    Write-Host "       .\start_dedicated_server_wizard.ps1 -Mode start -ServerDir `"$resolvedServer`""
}

function Start-DedicatedServerConsole {
    $resolvedServer = Resolve-ServerDirectory -ExplicitDir $ServerDir
    $statePath = Join-Path $resolvedServer 'launcher_state.json'
    if ([string]::IsNullOrWhiteSpace($GameDir) -and (Test-Path -LiteralPath $statePath)) {
        try {
            $st = Get-Content -LiteralPath $statePath -Raw -Encoding UTF8 | ConvertFrom-Json
            if (Get-JsonPropValue $st 'gameDir') { $GameDir = [string](Get-JsonPropValue $st 'gameDir') }
            if (-not $script:PortWasBound -and (Get-JsonPropValue $st 'port')) { $Port = [int](Get-JsonPropValue $st 'port') }
            if (-not $script:NoMoonoWasBound -and (Get-JsonPropValue $st 'noMoono')) { $NoMoono = $true }
        } catch { }
    }
    $resolvedGame = Resolve-GameDirectory -ExplicitDir $GameDir

    if (-not (Test-Path -LiteralPath (Join-Path $resolvedServer 'dedicated_server.json'))) {
        Invoke-DedicatedSetup
    }

    $existingProc = Get-TrackedServerProcess -TargetServerDir $resolvedServer
    if ($null -ne $existingProc -and -not $existingProc.HasExited) {
        throw "专用服务器已在运行中（PID=$($existingProc.Id)）。如需重启，请先执行 -Mode stop。"
    }

    $logDir = Join-Path $resolvedServer 'logs'
    $controlDir = Join-Path $resolvedServer 'control'
    New-Item -ItemType Directory -Path $logDir, $controlDir -Force | Out-Null
    $pidFile = Join-Path $resolvedServer 'server.pid'

    $useMoono = (-not $NoMoono) -and (Test-Path -LiteralPath $MoonoExePath)
    $isFork = $false
    if ($useMoono) {
        $isFork = Test-MoonoDedicatedFork -ExePath $MoonoExePath
        Write-MpSafeMoonoSettings -SettingsPath (Get-MoonoSettingsPath -IsolatedServerDir $resolvedServer) -BackupDir (Join-Path $resolvedServer 'backup')
    } elseif (-not $NoMoono) {
        throw "未安装 OniMoono（$MoonoExePath）。请先执行 -Mode setup 或 -Mode install-moono，或追加 -NoMoono。"
    }

    $env:ONI_TOGETHER_DEDICATED = '1'
    $env:ONI_MOONO_DEDICATED = '1'
    $env:ONI_DEDICATED_RUN_HOME = $resolvedServer
    if (-not $useMoono) {
        $env:SteamAppId = '457140'
    }

    if ($AutoNew) {
        $useSeed = if ($Seed -gt 0) { $Seed } else { Get-Random -Minimum 100000 -Maximum 999999 }
        $colony = if (-not [string]::IsNullOrWhiteSpace($SaveName)) { $SaveName.Trim() } else { 'SharedGalaxy' }
        $cluster = Get-ClusterIdForHomes -HomeCount $Homes -ExplicitCluster $ClusterId
        $harnessDir = Join-Path $resolvedServer 'harness'
        New-Item -ItemType Directory -Path $harnessDir -Force | Out-Null
        $env:ONI_TOGETHER_TEST_DIR = $harnessDir
        $env:ONI_TOGETHER_AUTO = "new|$useSeed|0.0.0.0|$Port|$colony|$cluster"
        Write-Host "[新宇宙] 首次启动将自动创建：$colony (cluster=$cluster, seed=$useSeed, port=$Port)" -ForegroundColor Cyan
    }

    $panelProc = $null
    if ($WithWebPanel) {
        Write-WebPanelConfigIfRequested -TargetServerDir $resolvedServer -ResolvedGameDir $resolvedGame
        $panelEntry = Join-Path $KitRoot 'tools\web-panel\server\dist\src\index.js'
        if (-not (Test-Path -LiteralPath $panelEntry)) {
            $panelEntry = Join-Path (Split-Path -Parent (Split-Path -Parent $KitRoot)) 'tools\web-panel\server\dist\src\index.js'
        }
        if (Test-Path -LiteralPath $panelEntry) {
            $env:PANEL_DATA_DIR = Join-Path $resolvedServer 'panel-data'
            $panelHost = if ($LanWebPanel) { '0.0.0.0' } else { '127.0.0.1' }
            $env:PANEL_HOST = $panelHost
            $env:PANEL_PORT = "$DefaultWebPanelPort"
            $panelRootDir = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $panelEntry)))
            $panelProc = Start-Process -FilePath 'node' -ArgumentList @((Format-WinArg $panelEntry)) -WorkingDirectory $panelRootDir -PassThru
            Write-Host "[Web面板] 已启动 (PID=$($panelProc.Id)) -> http://$panelHost`:$DefaultWebPanelPort" -ForegroundColor Green
        } else {
            Write-Warning '未找到已构建的 tools/web-panel/server/dist/src/index.js；已生成 panel_config.json，请先在 web-panel 目录构建后启动。'
        }
    }

    if (-not ('OniReleaseSignal' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Threading;
public static class OniReleaseSignal {
    private static int _stop;
    private static int _installed;
    public static bool StopRequested { get { return Volatile.Read(ref _stop) != 0; } }
    public static void Reset() { Volatile.Write(ref _stop, 0); }
    public static void Install() {
        if (Interlocked.Exchange(ref _installed, 1) == 0) {
            try { Console.CancelKeyPress += Handler; } catch { }
        }
    }
    public static void Uninstall() {
        if (Interlocked.Exchange(ref _installed, 0) != 0) {
            try { Console.CancelKeyPress -= Handler; } catch { }
        }
    }
    private static void Handler(object sender, ConsoleCancelEventArgs e) {
        e.Cancel = true;
        Volatile.Write(ref _stop, 1);
    }
}
'@
    }
    [OniReleaseSignal]::Reset()
    [OniReleaseSignal]::Install()

    Write-Host ''
    Write-Host '============================================================' -ForegroundColor Cyan
    Write-Host " ONI Together 专用服务器控制台 (Protocol $ProtocolVersion)" -ForegroundColor Cyan
    Write-Host " 引擎模式 : $(if ($useMoono) { if ($isFork) { 'OniMoono 专用服分支' } else { '官方 OniMoono v' + $MoonoVersion } } else { '原版 Unity Mono' })"
    Write-Host " 隔离目录 : $resolvedServer"
    Write-Host " 连接端口 : UDP $Port（游戏） / TCP $($Port + 1)（存档传输）"
    Write-Host " 控制通道 : $controlDir\cmd.txt（可写入 /save、/stop、/status）"
    Write-Host ' 优雅停服 : 在本窗口按 Ctrl+C（自动执行 /save + /stop）'
    Write-Host '============================================================' -ForegroundColor Cyan

    $backoff = 5
    try {
        while (-not [OniReleaseSignal]::StopRequested) {
            $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
            $outLog = Join-Path $logDir "server_${stamp}.out.log"
            $errLog = Join-Path $logDir "server_${stamp}.err.log"
            $playerLog = Join-Path $logDir "Player_${stamp}.log"

            if ($useMoono) {
                $argList = @()
                if ($isFork) {
                    $argList += '--dedicated-server'
                } else {
                    # 官方未修改版 v2026.12.04.01 不含 --dedicated-server 参数；通过环境变量触发专服模式。
                    $argList += @('--headless', '--allow-multiple', '--crash-dialog', 'off', '--no-focus')
                }
                $argList += @('--run-home', $resolvedServer, '--game', $resolvedGame, '--gc', $GcMode, '--log', $playerLog)
                $quoted = ($argList | ForEach-Object { Format-WinArg $_ }) -join ' '
                $proc = Start-Process -FilePath $MoonoExePath -ArgumentList $quoted -WorkingDirectory $resolvedServer -RedirectStandardOutput $outLog -RedirectStandardError $errLog -PassThru
            } else {
                $gameExe = Join-Path $resolvedGame 'OxygenNotIncluded.exe'
                $quoted = "-logFile $(Format-WinArg $playerLog)"
                $proc = Start-Process -FilePath $gameExe -ArgumentList $quoted -WorkingDirectory $resolvedGame -RedirectStandardOutput $outLog -RedirectStandardError $errLog -PassThru
            }
            try { $null = $proc.Handle } catch { }
            Write-Utf8NoBomFile -Path $pidFile -Content "$($proc.Id)`n"
            $startedAt = Get-Date
            Write-Host "[$(Get-Date -Format 'HH:mm:ss')] 已启动 PID=$($proc.Id)，日志：$playerLog" -ForegroundColor Green

            while (-not $proc.HasExited) {
                if ([OniReleaseSignal]::StopRequested) {
                    Write-Host "[$(Get-Date -Format 'HH:mm:ss')] 收到 Ctrl+C，正在执行 /save 与 /stop ..." -ForegroundColor Yellow
                    Stop-DedicatedServerGracefully -TargetServerDir $resolvedServer -TimeoutSec $StopGraceSec
                    break
                }
                Start-Sleep -Seconds 1
            }

            if (Test-Path -LiteralPath $pidFile) { Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue }
            if ([OniReleaseSignal]::StopRequested -or $NoWatchdog) { break }

            $statusPath = Join-Path $resolvedServer 'server_status.json'
            if ($proc.ExitCode -eq 0 -and (Test-Path -LiteralPath $statusPath)) {
                try {
                    $stJson = Get-Content -LiteralPath $statusPath -Raw -Encoding UTF8 | ConvertFrom-Json
                    if ($stJson.state -eq 'stopped') {
                        Write-Host "[$(Get-Date -Format 'HH:mm:ss')] 服务器已通过 /stop 正常退出。" -ForegroundColor Green
                        break
                    }
                } catch { }
            }

            $uptime = ((Get-Date) - $startedAt).TotalSeconds
            if ($uptime -ge 120) { $backoff = 5 }
            Write-Warning "服务器异常退出（ExitCode=$($proc.ExitCode), Uptime=$([Math]::Round($uptime))s），${backoff}s 后自动重启..."
            for ($i = 0; $i -lt $backoff -and -not [OniReleaseSignal]::StopRequested; $i++) {
                Start-Sleep -Seconds 1
            }
            $backoff = [Math]::Min(300, $backoff * 2)
        }
    } finally {
        [OniReleaseSignal]::Uninstall()
        if ($null -ne $panelProc -and -not $panelProc.HasExited) {
            try { Stop-Process -Id $panelProc.Id -Force -ErrorAction SilentlyContinue } catch { }
        }
    }
}

function Show-DedicatedStatus {
    $resolvedServer = Resolve-ServerDirectory -ExplicitDir $ServerDir
    Write-Host "=== ONI Together 专用服务器状态 ===" -ForegroundColor Cyan
    Write-Output "SERVER_DIR=$resolvedServer"
    Write-Output "GAME_DIR=$(try { Resolve-GameDirectory -ExplicitDir $GameDir } catch { 'not_found' })"

    $proc = Get-TrackedServerProcess -TargetServerDir $resolvedServer
    if ($null -ne $proc -and -not $proc.HasExited) {
        Write-Output "PROCESS_RUNNING=True pid=$($proc.Id)"
    } else {
        Write-Output 'PROCESS_RUNNING=False'
    }

    $dllPath = Join-Path $resolvedServer "Documents\Klei\OxygenNotIncluded\mods\Dev\$ModFolderName\ONI_Together.dll"
    if (Test-Path -LiteralPath $dllPath) {
        $h = (Get-FileHash -LiteralPath $dllPath -Algorithm SHA256).Hash.ToLowerInvariant()
        Write-Output "MOD_DLL_SHA256=$h ($(if ($h -eq $ExpectedDllSha256) { 'OK' } else { 'MISMATCH' }))"
    } else {
        Write-Output 'MOD_DLL_SHA256=not_installed'
    }

    $moonoExists = Test-Path -LiteralPath $MoonoExePath
    $isFork = if ($moonoExists) { Test-MoonoDedicatedFork -ExePath $MoonoExePath } else { $false }
    Write-Output "MOONO_INSTALLED=$moonoExists path=$MoonoExePath fork_dedicated=$isFork"

    $settingsPath = Get-MoonoSettingsPath -IsolatedServerDir $resolvedServer
    if (Test-Path -LiteralPath $settingsPath) {
        try {
            $sj = Get-Content -LiteralPath $settingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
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

    $cfgPath = Join-Path $resolvedServer 'dedicated_server.json'
    if (Test-Path -LiteralPath $cfgPath) {
        try {
            $cj = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
            Write-Output "DEDICATED_CONFIG=port=$($cj.Port) save=`"$($cj.SavePath)`" maxPlayers=$($cj.MaxPlayers)"
        } catch {
            Write-Output 'DEDICATED_CONFIG=INVALID_JSON'
        }
    } else {
        Write-Output 'DEDICATED_CONFIG=missing'
    }

    $statusPath = Join-Path $resolvedServer 'server_status.json'
    if (Test-Path -LiteralPath $statusPath) {
        Write-Output "HEARTBEAT=$(Get-Content -LiteralPath $statusPath -Raw -Encoding UTF8 | ConvertFrom-Json | ConvertTo-Json -Compress)"
    }
}

function Show-InteractiveMenu {
    while ($true) {
        Write-Host ''
        Write-Host '================================================' -ForegroundColor Cyan
        Write-Host "  ONI Together 专用服务器向导 (Protocol $ProtocolVersion)" -ForegroundColor Cyan
        Write-Host '================================================' -ForegroundColor Cyan
        Write-Host '  1. 首次部署（安装纯净 Mod + 官方 Moono + 防火墙）'
        Write-Host '  2. 启动专用服务器（前台控制台，Ctrl+C 安全停服）'
        Write-Host '  3. 查看服务器状态'
        Write-Host '  4. 安全保存并停止服务器'
        Write-Host '  5. 仅安装 / 修复官方 OniMoono (v2026.12.04.01)'
        Write-Host '  6. 仅更新专用服务器 Mod 到当前套件版本'
        Write-Host '  7. 创建桌面快捷方式'
        Write-Host '  0. 退出'
        Write-Host ''
        $choice = Read-Host '请输入选项编号'
        try {
            switch ($choice.Trim()) {
                '1' {
                    $ansFw = Read-Host '是否尝试添加 Windows 防火墙放行规则？(Y/n)'
                    if ($ansFw -notmatch '^[Nn]') { $script:ConfigureFirewall = $true }
                    $ansNew = Read-Host '首次启动是否自动生成新共享宇宙存档？(y/N)'
                    if ($ansNew -match '^[Yy]') { $script:AutoNew = $true }
                    Invoke-DedicatedSetup
                }
                '2' { Start-DedicatedServerConsole }
                '3' { Show-DedicatedStatus }
                '4' { Stop-DedicatedServerGracefully -TargetServerDir (Resolve-ServerDirectory -ExplicitDir $ServerDir) -TimeoutSec $StopGraceSec }
                '5' { Install-OfficialMoono -ExplicitZip $MoonoZip -IsolatedServerDir (Resolve-ServerDirectory -ExplicitDir $ServerDir) }
                '6' {
                    $sd = Resolve-ServerDirectory -ExplicitDir $ServerDir
                    $ms = Resolve-ModSourceDirectory -ExplicitDir $ModSource
                    $target = if ($NoMoono) {
                        Join-Path ([Environment]::GetFolderPath('MyDocuments')) "Klei\OxygenNotIncluded\mods\Dev\$ModFolderName"
                    } else {
                        Join-Path $sd "Documents\Klei\OxygenNotIncluded\mods\Dev\$ModFolderName"
                    }
                    Install-CleanModFolder -SourceDir $ms -TargetDir $target -AllowMismatch:$Force
                }
                '7' { New-DesktopShortcutForBat }
                '0' { return }
                default { Write-Warning '无效选项，请输入 0-7。' }
            }
        } catch {
            Write-Host "[错误] $($_.Exception.Message)" -ForegroundColor Red
        }
    }
}

switch ($Mode) {
    'menu'          { Show-InteractiveMenu }
    'setup'         { Invoke-DedicatedSetup }
    'start'         { Start-DedicatedServerConsole }
    'stop'          { Stop-DedicatedServerGracefully -TargetServerDir (Resolve-ServerDirectory -ExplicitDir $ServerDir) -TimeoutSec $StopGraceSec }
    'status'        { Show-DedicatedStatus }
    'install-moono' {
        $iso = if (-not [string]::IsNullOrWhiteSpace($ServerDir)) { Resolve-ServerDirectory -ExplicitDir $ServerDir } else { '' }
        Install-OfficialMoono -ExplicitZip $MoonoZip -IsolatedServerDir $iso
    }
    'update' {
        $sd = Resolve-ServerDirectory -ExplicitDir $ServerDir
        $ms = Resolve-ModSourceDirectory -ExplicitDir $ModSource
        $target = if ($NoMoono) {
            Join-Path ([Environment]::GetFolderPath('MyDocuments')) "Klei\OxygenNotIncluded\mods\Dev\$ModFolderName"
        } else {
            Join-Path $sd "Documents\Klei\OxygenNotIncluded\mods\Dev\$ModFolderName"
        }
        Install-CleanModFolder -SourceDir $ms -TargetDir $target -AllowMismatch:$Force
    }
}

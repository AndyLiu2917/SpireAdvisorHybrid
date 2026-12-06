<#
.SYNOPSIS
    通用一键安装 SpireAdvisorHybrid 到《杀戮尖塔 2》mods\SpireAdvisorHybrid 目录。
    自动探测 Steam 游戏目录，显式保护原版 mods\SpireAdvisor 不被触碰。
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$SourceDistDir = "",
    [string]$GameModsRoot = "",
    [switch]$PreserveExistingConfig
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($SourceDistDir)) {
    $SourceDistDir = Join-Path $repoRoot "dist\SpireAdvisorHybrid"
}

if ([string]::IsNullOrWhiteSpace($GameModsRoot)) {
    $candidates = @(
        "C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\mods",
        "D:\SteamLibrary\steamapps\common\Slay the Spire 2\mods",
        "E:\SteamLibrary\steamapps\common\Slay the Spire 2\mods",
        "E:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\mods"
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath (Split-Path -Parent $c)) {
            $GameModsRoot = $c
            break
        }
    }
    if ([string]::IsNullOrWhiteSpace($GameModsRoot)) {
        throw "未能自动定位《杀戮尖塔 2》目录，请使用 -GameModsRoot 参数手动指定 <游戏目录>\mods"
    }
}

$GameModsRoot = [IO.Path]::GetFullPath($GameModsRoot).TrimEnd('\', '/')
$targetDir = Join-Path $GameModsRoot "SpireAdvisorHybrid"
$protectedOriginalDir = Join-Path $GameModsRoot "SpireAdvisor"

$normTarget = [System.IO.Path]::GetFullPath($targetDir).TrimEnd('\')
$normProtected = [System.IO.Path]::GetFullPath($protectedOriginalDir).TrimEnd('\')
if ($normTarget.Equals($normProtected, [System.StringComparison]::OrdinalIgnoreCase) -or
    $normTarget.StartsWith($normProtected + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "SAFETY ABORT: 目标路径触碰受保护的原版 SpireAdvisor 目录: $normTarget"
}

if (-not (Test-Path -LiteralPath $SourceDistDir)) {
    throw "源构建包不存在，请先运行 .\scripts\Build-Release.ps1：$SourceDistDir"
}
$required = @("spire_advisor_hybrid.manifest.json", "spire_advisor_hybrid.dll", "SpireAdvisorHybrid.SolverCore.dll")
foreach ($file in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $SourceDistDir $file) -PathType Leaf)) {
        throw "构建包缺少文件 $file"
    }
}

$backupConfig = $null
$existingConfigPath = Join-Path $targetDir "spire_advisor_hybrid.json"
if ($PreserveExistingConfig -and (Test-Path -LiteralPath $existingConfigPath)) {
    $backupConfig = [IO.File]::ReadAllBytes($existingConfigPath)
}

if ($PSCmdlet.ShouldProcess($targetDir, "安装独立 Mod SpireAdvisorHybrid（不触碰 mods\SpireAdvisor）")) {
    if (Get-Process -Name SlayTheSpire2 -ErrorAction SilentlyContinue) {
        throw "请关闭游戏后再安装。"
    }
    New-Item -ItemType Directory -Path $GameModsRoot -Force | Out-Null
    $gameDir = Split-Path -Parent $GameModsRoot
    $stage = Join-Path $gameDir ("SpireAdvisorHybrid.stage-" + [guid]::NewGuid().ToString('N'))
    $oldMod = $null
    if (Test-Path -LiteralPath $targetDir) {
        $resolved = (Resolve-Path -LiteralPath $targetDir).Path
        if ($resolved -ne $normTarget -or
            (Get-Item -LiteralPath $resolved).Attributes -band [IO.FileAttributes]::ReparsePoint -or
            (Get-Item -LiteralPath (Split-Path -Parent $resolved)).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "不支持链接形式的游戏 Mod 目录 $resolved"
        }
        $oldMod = Join-Path $gameDir ("SpireAdvisorHybrid.backup-" + [guid]::NewGuid().ToString('N'))
    }
    Copy-Item -LiteralPath $SourceDistDir -Destination $stage -Recurse
    if ($null -ne $backupConfig) {
        [IO.File]::WriteAllBytes((Join-Path $stage "spire_advisor_hybrid.json"), $backupConfig)
    }
    if (Get-Process -Name SlayTheSpire2 -ErrorAction SilentlyContinue) {
        throw "游戏已启动，安装暂存于 $stage"
    }
    if ($oldMod) {
        [IO.Directory]::Move($normTarget, $oldMod)
    }
    try {
        [IO.Directory]::Move($stage, $normTarget)
    } catch {
        if ($oldMod) {
            [IO.Directory]::Move($oldMod, $normTarget)
        }
        throw
    }
    if ($oldMod) {
        Write-Host "旧安装已备份到 $oldMod"
    }

    Write-Host "[OK] 已安装 SpireAdvisorHybrid 到: $targetDir" -ForegroundColor Green
    Write-Host "[SAFE] 未触碰原版目录: $protectedOriginalDir" -ForegroundColor Cyan
}

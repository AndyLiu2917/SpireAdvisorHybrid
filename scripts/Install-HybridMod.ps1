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
New-Item -ItemType Directory -Path $GameModsRoot -Force | Out-Null

$backupConfig = $null
$existingConfigPath = Join-Path $targetDir "spire_advisor_hybrid.json"
if ($PreserveExistingConfig -and (Test-Path -LiteralPath $existingConfigPath)) {
    $backupConfig = Get-Content -LiteralPath $existingConfigPath -Raw -Encoding UTF8
}

if ($PSCmdlet.ShouldProcess($targetDir, "安装独立 Mod SpireAdvisorHybrid（不触碰 mods\SpireAdvisor）")) {
    if (Test-Path -LiteralPath $targetDir) {
        Remove-Item -LiteralPath $targetDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
    Copy-Item -Path (Join-Path $SourceDistDir "*") -Destination $targetDir -Recurse -Force

    if ($null -ne $backupConfig) {
        Set-Content -LiteralPath $existingConfigPath -Value $backupConfig -Encoding UTF8
    }

    Write-Host "[OK] 已安装 SpireAdvisorHybrid 到: $targetDir" -ForegroundColor Green
    Write-Host "[SAFE] 未触碰原版目录: $protectedOriginalDir" -ForegroundColor Cyan
}

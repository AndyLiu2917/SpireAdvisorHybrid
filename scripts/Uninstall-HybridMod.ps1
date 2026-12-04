<#
.SYNOPSIS
    通用一键卸载 SpireAdvisorHybrid（仅删除 mods\SpireAdvisorHybrid，绝不触碰 mods\SpireAdvisor）。
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$GameModsRoot = ""
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($GameModsRoot)) {
    $candidates = @(
        "C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\mods",
        "D:\SteamLibrary\steamapps\common\Slay the Spire 2\mods",
        "E:\SteamLibrary\steamapps\common\Slay the Spire 2\mods",
        "E:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\mods"
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath (Join-Path $c "SpireAdvisorHybrid")) {
            $GameModsRoot = $c
            break
        }
    }
    if ([string]::IsNullOrWhiteSpace($GameModsRoot)) {
        Write-Host "[INFO] 未检测到已安装的 SpireAdvisorHybrid 目录（如需指定路径请传 -GameModsRoot）" -ForegroundColor Yellow
        exit 0
    }
}

$targetDir = Join-Path $GameModsRoot "SpireAdvisorHybrid"
$protectedOriginalDir = Join-Path $GameModsRoot "SpireAdvisor"

$normTarget = [System.IO.Path]::GetFullPath($targetDir).TrimEnd('\')
$normProtected = [System.IO.Path]::GetFullPath($protectedOriginalDir).TrimEnd('\')
if ($normTarget.Equals($normProtected, [System.StringComparison]::OrdinalIgnoreCase) -or
    $normTarget.StartsWith($normProtected + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "SAFETY ABORT: 卸载目标路径触碰受保护的原版 SpireAdvisor 目录: $normTarget"
}

if (-not (Test-Path -LiteralPath $targetDir)) {
    Write-Host "[INFO] 未检测到已安装的 SpireAdvisorHybrid 目录: $targetDir" -ForegroundColor Yellow
    exit 0
}

if ($PSCmdlet.ShouldProcess($targetDir, "卸载独立 Mod SpireAdvisorHybrid")) {
    Remove-Item -LiteralPath $targetDir -Recurse -Force
    Write-Host "[OK] 已彻底卸载: $targetDir" -ForegroundColor Green
    Write-Host "[SAFE] 原版目录保持完好: $protectedOriginalDir" -ForegroundColor Cyan
}

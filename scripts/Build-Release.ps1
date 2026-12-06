<#
.SYNOPSIS
    一键构建 SpireAdvisorHybrid 发行版：编译 Release、运行纯 CPU 单元测试、执行二进制防冲突审计并打包 Release Zip。
#>
[CmdletBinding()]
param(
    [string]$DotnetExe = "dotnet",
    [string]$Sts2RefsDir = "",
    [string]$GameDataDir = "",
    [string]$Version = "1.7.4-hybrid.1",
    [string]$GameVersion = "0.114.0"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Sts2RefsDir)) {
    $Sts2RefsDir = Join-Path $repoRoot "refs"
}

$distModDir = Join-Path $repoRoot "dist\SpireAdvisorHybrid"
$releaseZip = Join-Path $repoRoot "dist\SpireAdvisorHybrid-v$Version-STS2-v$GameVersion.zip"
$shaFile = Join-Path $repoRoot "dist\SHA256SUMS.txt"
$auditJson = Join-Path $repoRoot "dist\static_conflict_audit.json"
$manifest = Join-Path $repoRoot "src\SpireAdvisorHybrid\SpireAdvisorHybrid.json"
$metadata = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
if ($metadata.version -ne $Version -or $metadata.min_game_version -ne $GameVersion) {
    throw "Release version and game version must match the manifest."
}

Write-Host "[1/5] 编译解决方案 (Release)..." -ForegroundColor Cyan
& $DotnetExe build (Join-Path $repoRoot "SpireAdvisorHybrid.sln") -c Release -m:4 -nodeReuse:false -p:UseSharedCompilation=false "-p:Sts2RefsDir=$Sts2RefsDir" "-p:PathMap=$repoRoot=/_/SpireAdvisorHybrid"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[2/5] 组装脱敏 Mod 包: $distModDir" -ForegroundColor Cyan
if (Test-Path -LiteralPath $distModDir) {
    $resolved = (Resolve-Path -LiteralPath $distModDir).Path
    if ($resolved -ne [IO.Path]::GetFullPath($distModDir) -or
        (Get-Item -LiteralPath $resolved).Attributes -band [IO.FileAttributes]::ReparsePoint -or
        (Get-Item -LiteralPath (Split-Path -Parent $resolved)).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Unexpected build output path: $resolved"
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $distModDir | Out-Null

Copy-Item -LiteralPath $manifest -Destination (Join-Path $distModDir "spire_advisor_hybrid.manifest.json") -Force
Copy-Item -LiteralPath (Join-Path $repoRoot "src\SpireAdvisorHybrid\bin\Release\net9.0\SpireAdvisorHybrid.dll") -Destination (Join-Path $distModDir "SpireAdvisorHybrid.dll") -Force
Copy-Item -LiteralPath (Join-Path $distModDir "SpireAdvisorHybrid.dll") -Destination (Join-Path $distModDir "spire_advisor_hybrid.dll") -Force
Copy-Item -LiteralPath (Join-Path $repoRoot "src\SpireAdvisorHybrid.SolverCore\bin\Release\net9.0\SpireAdvisorHybrid.SolverCore.dll") -Destination (Join-Path $distModDir "SpireAdvisorHybrid.SolverCore.dll") -Force
Copy-Item -LiteralPath (Join-Path $repoRoot "config\spire_advisor_hybrid.default.json") -Destination (Join-Path $distModDir "spire_advisor_hybrid.json") -Force
Copy-Item -LiteralPath (Join-Path $repoRoot "server") -Destination (Join-Path $distModDir "server") -Recurse -Force
Copy-Item -LiteralPath (Join-Path $repoRoot "vocab") -Destination (Join-Path $distModDir "vocab") -Recurse -Force
Copy-Item -LiteralPath (Join-Path $repoRoot "LICENSE.SpireAdvisor") -Destination (Join-Path $distModDir "LICENSE.SpireAdvisor") -Force
Copy-Item -LiteralPath (Join-Path $repoRoot "LICENSE.CombatSolver") -Destination (Join-Path $distModDir "LICENSE.CombatSolver") -Force
Copy-Item -LiteralPath (Join-Path $repoRoot "THIRD_PARTY_NOTICES.md") -Destination (Join-Path $distModDir "THIRD_PARTY_NOTICES.md") -Force

Write-Host "[3/5] 执行二进制防冲突静态审计..." -ForegroundColor Cyan
& (Join-Path $PSScriptRoot "Audit-HybridMod.ps1") -DistDir $distModDir -OutJson $auditJson -DotnetExe $DotnetExe
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[4/5] 运行纯 CPU 单元测试..." -ForegroundColor Cyan
if (-not [string]::IsNullOrWhiteSpace($GameDataDir)) {
    $env:STS2_GAME_DATA_DIR = $GameDataDir
}
$testDll = Join-Path $repoRoot "src\SpireAdvisorHybrid.Tests\bin\Release\net9.0\SpireAdvisorHybrid.Tests.dll"
& $DotnetExe $testDll
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[5/5] 打包 Release Zip 与 SHA256SUMS.txt..." -ForegroundColor Cyan
if (Test-Path -LiteralPath $releaseZip) { Remove-Item -LiteralPath $releaseZip -Force }
Compress-Archive -Path $distModDir -DestinationPath $releaseZip -CompressionLevel Optimal

$zipHash = (Get-FileHash -LiteralPath $releaseZip -Algorithm SHA256).Hash.ToLower()
"$zipHash  $(Split-Path -Leaf $releaseZip)" | Set-Content -LiteralPath $shaFile -Encoding ASCII

Write-Host "[DONE] Release Zip: $releaseZip" -ForegroundColor Green
Write-Host "[DONE] SHA256SUMS:  $shaFile" -ForegroundColor Green

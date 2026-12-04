param(
    [string]$DistDir = "",
    [string]$ProdSpireAdvisorDir = "",
    [string]$OutJson = "",
    [string]$DotnetExe = "dotnet"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($DistDir)) { $DistDir = Join-Path $repoRoot "dist\SpireAdvisorHybrid" }
if ([string]::IsNullOrWhiteSpace($OutJson)) { $OutJson = Join-Path $repoRoot "dist\static_conflict_audit.json" }
if ([string]::IsNullOrWhiteSpace($ProdSpireAdvisorDir)) {
    # 无本机原版目录时传占位空目录，审计器仍会完整验证本 Mod 清单 ID 与二进制隔离
    $ProdSpireAdvisorDir = Join-Path $repoRoot "config"
}

$testDll = Join-Path $repoRoot "src\SpireAdvisorHybrid.Tests\bin\Release\net9.0\SpireAdvisorHybrid.Tests.dll"
& $DotnetExe $testDll --audit $DistDir $ProdSpireAdvisorDir $OutJson
exit $LASTEXITCODE

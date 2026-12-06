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
if ($LASTEXITCODE) { exit $LASTEXITCODE }
$source = Join-Path $repoRoot "src\SpireAdvisorHybrid"
$lines = @(Get-ChildItem -LiteralPath $source -Filter '*.cs' -Recurse |
    Where-Object FullName -NotMatch '[\\/](obj|bin)[\\/]' |
    Select-String -Pattern 'new CanvasLayer', 'new Harmony\(', 'HarmonyId\s*=', 'SpireAdvisorTopBarWinRate', 'yuuluo\.spireadvisor')
$bad = @($lines | Where-Object {
    $_.Line -match 'yuuluo\.spireadvisor|SpireAdvisorTopBarWinRate' -or
    ($_.Line -match 'new CanvasLayer' -and $_.Line -notmatch 'Name\s*=\s*"SpireAdvisorHybrid') -or
    ($_.Line -match 'new Harmony\(' -and $_.Line -notmatch 'new Harmony\(HarmonyId\)') -or
    ($_.Line -match 'HarmonyId\s*=' -and $_.Line -notmatch '"com\.spirenet\.advisor\.hybrid')
})
$report = Get-Content -LiteralPath $OutJson -Raw | ConvertFrom-Json
$report.checks += [pscustomobject]@{
    id = 'source_harmony_and_canvas_names'
    status = if ($bad.Count -eq 0) { 'PASS' } else { 'FAIL' }
    detail = "Reviewed $($lines.Count) declarations/usages; $($bad.Count) unexpected entries."
}
$report.ok = $report.ok -and $bad.Count -eq 0
$report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $OutJson
if (!$report.ok) { exit 3 }
exit 0

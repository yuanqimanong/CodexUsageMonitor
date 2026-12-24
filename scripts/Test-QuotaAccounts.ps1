[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$output = Join-Path $repository 'artifacts\tests'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$executable = Join-Path $output 'QuotaAccountTests.exe'
$sources = @(
    'tests\QuotaAccountTests.cs'
    'src\CodexUsageMonitor\UsageMonitorService.cs'
    'src\CodexUsageMonitor\AccountProfileService.cs'
    'src\CodexUsageMonitor\AccountProfileService.Management.cs'
    'src\CodexUsageMonitor\AccountProfileService.Quota.cs'
    'src\CodexUsageMonitor\AccountQuota.cs'
    'src\CodexUsageMonitor\AccountSwitchChecks.cs'
    'src\CodexUsageMonitor\QuotaHistory.cs'
    'src\CodexUsageMonitor\CodexDesktopRestart.cs'
    'src\CodexUsageMonitor\AccountProfileService.Pets.cs'
    'src\CodexUsageMonitor\AppServerClient.cs'
    'src\CodexUsageMonitor\BuildInfo.cs'
    'src\CodexUsageMonitor\CodexLocator.cs'
    'src\CodexUsageMonitor\RateLimitParser.cs'
    'src\CodexUsageMonitor\Models.cs'
    'src\CodexUsageMonitor\JsonValue.cs'
    'src\CodexUsageMonitor\LocalSessionReader.cs'
    'src\CodexUsageMonitor\SessionMetrics.cs'
    'src\CodexUsageMonitor\LocalThreadCatalog.cs'
    'src\CodexUsageMonitor\LocalSqlite.cs'
    'src\CodexUsageMonitor\DesktopPetHistory.cs'
) | ForEach-Object { Join-Path $repository $_ }
& $compiler /nologo /target:exe /codepage:65001 /r:System.Web.Extensions.dll /r:System.Security.dll /out:$executable $sources
if ($LASTEXITCODE -ne 0) { throw 'Quota tests did not compile.' }
& $executable
if ($LASTEXITCODE -ne 0) { throw 'Quota tests failed.' }

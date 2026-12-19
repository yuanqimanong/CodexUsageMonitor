[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$output = Join-Path $repository 'artifacts\tests'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$executable = Join-Path $output 'AccountProfileTests.exe'
$sources = @(
    'tests\AccountProfileTests.cs'
    'tests\ConfigReadStub.cs'
    'src\CodexUsageMonitor\AppServerClient.cs'
    'src\CodexUsageMonitor\BuildInfo.cs'
    'src\CodexUsageMonitor\AccountProfileService.cs'
    'src\CodexUsageMonitor\AccountProfileService.Management.cs'
    'src\CodexUsageMonitor\CodexDesktopRestart.cs'
    'src\CodexUsageMonitor\AccountProfileService.Pets.cs'
    'src\CodexUsageMonitor\CodexLocator.cs'
    'src\CodexUsageMonitor\JsonValue.cs'
    'src\CodexUsageMonitor\LocalSessionReader.cs'
    'src\CodexUsageMonitor\LocalThreadCatalog.cs'
    'src\CodexUsageMonitor\LocalSqlite.cs'
    'src\CodexUsageMonitor\DesktopPetHistory.cs'
    'tests\DesktopPetHistoryTests.cs'
    'src\CodexUsageMonitor\SessionMetrics.cs'
) | ForEach-Object { Join-Path $repository $_ }
& $compiler /nologo /codepage:65001 /debug:pdbonly /target:exe /r:System.Security.dll /r:System.Web.Extensions.dll /out:$executable $sources
if ($LASTEXITCODE -ne 0) { throw 'Account profile checks did not compile.' }
& $executable
if ($LASTEXITCODE -ne 0) { throw 'Account profile checks failed.' }

#requires -Version 5.1
#requires -PSEdition Desktop
[CmdletBinding()]
param(
    [string]$CodexExecutable = (Get-Command codex.exe -ErrorAction Stop).Source,
    [string]$ApplicationPath
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (!$ApplicationPath) { $ApplicationPath = Join-Path $repo 'src\CodexUsageMonitor\bin\x64\Release\CodexUsageMonitor.exe' }
$app = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $ApplicationPath).Path)
$type = $app.GetType('CodexUsageMonitor.AppServerClient', $true)
$output = [IO.Path]::GetFullPath((Join-Path $repo 'artifacts\tests'))
$fixture = Join-Path $output ('pet-config-' + [guid]::NewGuid().ToString('N'))
$oldCli = $env:CODEX_USAGE_MONITOR_CODEX_EXE
$client = [Activator]::CreateInstance($type)
$other = [Activator]::CreateInstance($type)
try {
    $env:CODEX_USAGE_MONITOR_CODEX_EXE = (Resolve-Path -LiteralPath $CodexExecutable).Path
    $directory = [IO.Directory]::CreateDirectory((Join-Path $fixture 'home')).FullName
    $otherDirectory = [IO.Directory]::CreateDirectory((Join-Path $fixture 'other')).FullName
    $config = Join-Path $directory 'config.toml'
    $otherConfig = Join-Path $otherDirectory 'config.toml'
    $client.Start($directory)
    $other.Start($otherDirectory)
    $empty = $client.ReadDesktopPetConfig()
    if ($null -ne $empty.Selection -or $empty.FilePath -ne $config -or !$empty.Version) { throw 'Invalid empty user layer.' }

    $wrongHomeRejected = $false
    try { $null = $other.WriteDesktopPetSelection($empty, 'pet_wrong_home') } catch { $wrongHomeRejected = $true }
    if (!$wrongHomeRejected -or [IO.File]::Exists($otherConfig)) { throw 'A foreign snapshot was allowed to write another home.' }
    $first = $client.WriteDesktopPetSelection($empty, 'custom:local-pet')
    if ($client.ReadDesktopPetConfig().Selection -cne 'custom:local-pet') { throw 'Missing config could not be initialized.' }

    $encoding = New-Object Text.UTF8Encoding($false)
    [IO.File]::AppendAllText($config, "`n# keep this comment`navatar-overlay-mascot-width-px = 104`n[windows]`nsandbox = 'elevated'`n", $encoding)
    $changedHash = (Get-FileHash -LiteralPath $config).Hash
    $conflict = $false
    try { $null = $client.WriteDesktopPetSelection($first, 'pet_stale') } catch { $conflict = $true }
    if (!$conflict -or (Get-FileHash -LiteralPath $config).Hash -ne $changedHash) { throw 'A stale snapshot overwrote another edit.' }

    $cloud = $client.WriteDesktopPetSelection($client.ReadDesktopPetConfig(), 'pet_owned')
    if ($client.ReadDesktopPetConfig().Selection -cne 'pet_owned') { throw 'Wrong cloud pet selection.' }
    # Windows PowerShell converts ordinary $null to "" for a .NET string parameter.
    $null = $client.WriteDesktopPetSelection($cloud, [System.Management.Automation.Language.NullString]::Value)
    $remaining = [IO.File]::ReadAllText($config)
    if ($null -ne $client.ReadDesktopPetConfig().Selection -or $remaining -match 'selected-avatar-id' -or
        !$remaining.Contains('# keep this comment') -or !$remaining.Contains('avatar-overlay-mascot-width-px = 104') -or
        !$remaining.Contains("sandbox = 'elevated'")) { throw 'Clearing the selection changed unrelated TOML.' }
    Write-Output 'PASS official pet config user layer, guarded updates, clearing, isolation and concurrent edits'
} finally {
    $other.Dispose()
    $client.Dispose()
    $env:CODEX_USAGE_MONITOR_CODEX_EXE = $oldCli
    $target = [IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($target) -ne $output -or [IO.Path]::GetFileName($target) -notmatch '^pet-config-[0-9a-f]{32}$') {
        throw 'Invalid test cleanup target.'
    }
    for ($attempt = 0; $attempt -lt 20 -and [IO.Directory]::Exists($target); $attempt++) {
        try { Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction Stop }
        catch [IO.IOException] {
            if ($attempt -eq 19) { throw }
            Start-Sleep -Milliseconds 250
        }
    }
}

[CmdletBinding()]
param([switch]$VerifyLatest)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$root = Join-Path $repo 'artifacts\tests'
$fixture = Join-Path $root ('update-' + [Guid]::NewGuid().ToString('N'))
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$files = @('tests\ReleaseUpdaterTests.cs', 'src\CodexUsageMonitor\ReleaseUpdater.cs',
    'src\CodexUsageMonitor\JsonValue.cs') | ForEach-Object { Join-Path $repo $_ }
$old = Join-Path $fixture 'CodexUsageMonitor.exe'
$new = Join-Path $fixture 'next\CodexUsageMonitor.exe'
New-Item -ItemType Directory -Path (Split-Path -Parent $new) -Force | Out-Null
try {
    & $compiler /nologo /codepage:65001 /target:exe /r:System.Web.Extensions.dll /out:$old $files
    if ($LASTEXITCODE) { throw 'Cannot compile the test update host.' }
    & $compiler /nologo /codepage:65001 /target:exe /r:System.Web.Extensions.dll /define:UPDATED /out:$new $files
    if ($LASTEXITCODE) { throw 'Cannot compile the test replacement.' }
    if ($VerifyLatest) {
        & $old --verify-latest
        if ($LASTEXITCODE) { throw 'Could not verify public release assets.' }
    }
    $before = (Get-FileHash -LiteralPath $old).Hash
    & $old
    if ($LASTEXITCODE) { throw 'Update checks failed.' }
    $ready = Join-Path $fixture 'ready.txt'
    for ($i = 0; $i -lt 100 -and !(Test-Path -LiteralPath $ready); $i++) { Start-Sleep -Milliseconds 100 }
    Start-Sleep -Milliseconds 300
    $backups = @(Get-ChildItem -LiteralPath $fixture -Filter '*.bak' -File)
    if ((Get-Content -LiteralPath $ready -Raw) -ne '2.2.0' -or $backups.Count -ne 2 -or
        ($backups | Where-Object { (Get-FileHash -LiteralPath $_.FullName).Hash -ne $before }) -or
        (Get-ChildItem -LiteralPath $fixture -Filter '*.tmp' -File)) {
        throw 'The replacement did not start or the backup was incomplete.'
    }
    Write-Output 'PASS in-place replacement of a running fixture, two verified backups and new process handshake'
} finally {
    if ((Split-Path -Parent ([IO.Path]::GetFullPath($fixture))) -eq [IO.Path]::GetFullPath($root) -and
        (Split-Path -Leaf $fixture) -match '^update-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $fixture -Recurse -Force
    }
}

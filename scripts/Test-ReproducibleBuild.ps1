#requires -Version 5.1
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$src = Join-Path $repo 'src\CodexUsageMonitor'
$exe = 'bin\x64\Release\CodexUsageMonitor.exe'
$expected = (Get-FileHash -LiteralPath (Join-Path $src $exe) -Algorithm SHA256).Hash
$root = [IO.Path]::GetFullPath((Join-Path $repo 'artifacts\tests'))
$copy = Join-Path $root ('rebuild-' + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path $copy -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $repo 'NuGet.config') -Destination $copy
    $target = New-Item -ItemType Directory -Path (Join-Path $copy 'source')
    Get-ChildItem -LiteralPath $src | Where-Object { $_.Name -notin 'bin','obj' } |
        Copy-Item -Destination $target.FullName -Recurse
    $null = & (Join-Path $target.FullName 'build.ps1') -Configuration Release
    $actual = (Get-FileHash -LiteralPath (Join-Path $target.FullName $exe) -Algorithm SHA256).Hash
    if ($expected -ne $actual) { throw "Build differs between directories: $expected / $actual" }
    Write-Host "EXE SHA256 $actual"
} finally {
    if ((Split-Path -Parent ([IO.Path]::GetFullPath($copy))) -eq $root -and
        (Split-Path -Leaf $copy) -match '^rebuild-[a-f0-9]{32}$' -and (Test-Path -LiteralPath $copy)) {
        Remove-Item -LiteralPath $copy -Recurse -Force
    }
}

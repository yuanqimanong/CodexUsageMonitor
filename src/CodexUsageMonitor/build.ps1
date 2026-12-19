[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
$project = Join-Path $projectRoot 'CodexUsageMonitor.csproj'

function Resolve-MSBuild {
    $pathCommand = Get-Command 'MSBuild.exe' -ErrorAction SilentlyContinue
    if ($null -ne $pathCommand) {
        return $pathCommand.Source
    }

    $programFilesX86 = [Environment]::GetFolderPath(
        [Environment+SpecialFolder]::ProgramFilesX86)
    $vswhere = Join-Path $programFilesX86 `
        'Microsoft Visual Studio\Installer\vswhere.exe'

    if (Test-Path -LiteralPath $vswhere) {
        $installations = @(
            & $vswhere `
                -products '*' `
                -requires Microsoft.Component.MSBuild `
                -property installationPath `
                -latest
        )

        foreach ($installation in $installations) {
            if ([string]::IsNullOrWhiteSpace($installation)) {
                continue
            }

            foreach ($relativePath in @(
                'MSBuild\Current\Bin\MSBuild.exe',
                'MSBuild\15.0\Bin\MSBuild.exe'
            )) {
                $candidate = Join-Path $installation.Trim() $relativePath
                if (Test-Path -LiteralPath $candidate) {
                    return $candidate
                }
            }
        }
    }

    throw @'
MSBuild was not found. Install Visual Studio Build Tools 2019 or newer
with the .NET desktop build tools and .NET Framework 4 targeting pack,
then run this script again.
'@
}

$msbuild = Resolve-MSBuild

# Regenerate the checked-in icon only when the artwork changes. Windows PNG
# encoders can produce different streams from exactly the same pixels.

& $msbuild $project /t:Restore /p:Configuration=$Configuration /p:Platform=x64 /nologo /verbosity:minimal | Out-Host
if ($LASTEXITCODE -ne 0) {
    throw "NuGet restore failed with exit code $LASTEXITCODE."
}

$assetsPath = Join-Path $projectRoot 'obj\project.assets.json'
$assets = Get-Content -LiteralPath $assetsPath -Raw | ConvertFrom-Json
$referencePackage = $assets.libraries.PSObject.Properties |
    Where-Object { $_.Name -like 'Microsoft.NETFramework.ReferenceAssemblies.net40/*' } |
    Select-Object -First 1
if ($null -eq $referencePackage) {
    throw 'The restored assets do not contain the .NET Framework 4.0 reference package.'
}

$referenceRoot = $null
foreach ($packageFolder in $assets.packageFolders.PSObject.Properties.Name) {
    $candidate = Join-Path (Join-Path $packageFolder $referencePackage.Value.path) 'build'
    if (Test-Path -LiteralPath (Join-Path $candidate '.NETFramework\v4.0\mscorlib.dll') -PathType Leaf) {
        $referenceRoot = $candidate
        break
    }
}
if (-not $referenceRoot) {
    throw 'The restored .NET Framework 4.0 reference assemblies could not be located.'
}

$compilerPackage = $assets.libraries.PSObject.Properties |
    Where-Object { $_.Name -like 'Microsoft.Net.Compilers.Toolset/*' } |
    Select-Object -First 1
$compilerRoot = $null
foreach ($packageFolder in $assets.packageFolders.PSObject.Properties.Name) {
    $candidate = Join-Path (Join-Path $packageFolder $compilerPackage.Value.path) 'tasks\net472'
    if (Test-Path -LiteralPath (Join-Path $candidate 'csc.exe') -PathType Leaf) {
        $compilerRoot = $candidate
        break
    }
}
if (-not $compilerRoot) { throw 'Pinned C# compiler not found.' }
Write-Host "Compiler $($compilerPackage.Name)"
# WPF temporary projects do not inherit the main project's generated NuGet imports.
# A global property gives them the same reference assemblies on clean build agents.
& $msbuild $project /t:Rebuild /p:Configuration=$Configuration /p:Platform=x64 `
    "/p:TargetFrameworkRootPath=$referenceRoot" "/p:CscToolPath=$compilerRoot" /p:CscToolExe=csc.exe `
    /nologo /verbosity:minimal | Out-Host
if ($LASTEXITCODE -ne 0) {
    throw "MSBuild failed with exit code $LASTEXITCODE."
}

$output = Join-Path $projectRoot "bin\x64\$Configuration\CodexUsageMonitor.exe"
if (-not (Test-Path -LiteralPath $output)) {
    throw "Build completed without the expected executable: $output"
}

Get-Item -LiteralPath $output |
    Select-Object FullName, Length, LastWriteTime

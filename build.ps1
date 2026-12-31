<#
.SYNOPSIS
    Release build, test, portable publish, and ZIP packaging script for DiskinfoGarden.

.DESCRIPTION
    Executes the full release pipeline from the repository root without modifying project structure:
      1. Restore & Release build of DiskinfoGarden.sln
      2. Run xUnit test suite (DiskinfoGarden.Tests)
      3. Publish portable edition of DiskinfoGarden.App
      4. Package portable ZIP and SHA-256 checksum into dist/

.EXAMPLE
    .\build.ps1
    Builds Release, runs all tests, publishes a self-contained single-file win-x64 portable edition,
    and outputs dist\DiskinfoGarden-v0.1.0-win-x64-portable.zip (+ .sha256).

.EXAMPLE
    .\build.ps1 -FrameworkDependent
    Builds a smaller framework-dependent portable edition (requires .NET 10 Desktop Runtime).

.EXAMPLE
    .\build.ps1 -Version 0.2.0 -Runtime win-arm64
    Overrides version metadata and target runtime identifier.
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',

    [string]$Runtime = 'win-x64',

    [string]$Version = '',

    [switch]$FrameworkDependent,

    [switch]$NoSingleFile,

    [switch]$SkipTests,

    [switch]$NoRestore,

    [switch]$CleanStageDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = $PSScriptRoot
$solutionPath = Join-Path $repoRoot 'DiskinfoGarden.sln'
$propsPath = Join-Path $repoRoot 'Directory.Build.props'
$appProjectPath = Join-Path $repoRoot 'src\DiskinfoGarden.App\DiskinfoGarden.App.csproj'
$testProjectPath = Join-Path $repoRoot 'tests\DiskinfoGarden.Tests\DiskinfoGarden.Tests.csproj'
$licensePath = Join-Path $repoRoot 'LICENSE'
$distDir = Join-Path $repoRoot 'dist'

function Write-Step {
    param([string]$Message)
    Write-Host ''
    Write-Host "=== $Message ===" -ForegroundColor Cyan
}

function Invoke-DotNet {
    param([string[]]$Arguments)
    Write-Host ("> dotnet " + ($Arguments -join ' ')) -ForegroundColor DarkGray
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet command failed with exit code $LASTEXITCODE."
    }
}

function Resolve-Version {
    param([string]$OverrideVersion, [string]$DirectoryBuildPropsPath)

    if (-not [string]::IsNullOrWhiteSpace($OverrideVersion)) {
        return $OverrideVersion.Trim()
    }

    if (Test-Path $DirectoryBuildPropsPath) {
        [xml]$props = Get-Content -Path $DirectoryBuildPropsPath -Encoding UTF8
        $verNode = $props.SelectSingleNode('/Project/PropertyGroup/Version')
        if ($null -ne $verNode -and -not [string]::IsNullOrWhiteSpace($verNode.InnerText)) {
            return $verNode.InnerText.Trim()
        }
    }

    throw "Could not determine version from '$DirectoryBuildPropsPath'. Pass -Version explicitly."
}

$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()

$resolvedVersion = Resolve-Version -OverrideVersion $Version -DirectoryBuildPropsPath $propsPath
$isSelfContained = -not $FrameworkDependent.IsPresent
$isSingleFile = -not $NoSingleFile.IsPresent
$flavorSuffix = if ($isSelfContained) { 'portable' } else { 'portable-fxdependent' }
$packageName = "DiskinfoGarden-v$resolvedVersion-$Runtime-$flavorSuffix"
$stageDir = Join-Path $distDir $packageName
$zipPath = Join-Path $distDir "$packageName.zip"
$shaPath = "$zipPath.sha256"

Write-Host "DiskinfoGarden Release Builder" -ForegroundColor Green
Write-Host "  Version        : $resolvedVersion"
Write-Host "  Configuration  : $Configuration"
Write-Host "  Runtime        : $Runtime"
Write-Host "  Self-Contained : $isSelfContained"
Write-Host "  Single-File    : $isSingleFile"
Write-Host "  Output ZIP     : $zipPath"

# Build common version override arguments only if caller passed -Version explicitly
$versionProps = @()
if (-not [string]::IsNullOrWhiteSpace($Version)) {
    $numericVer = ($resolvedVersion -split '-')[0]
    $parts = $numericVer.Split('.')
    $assemblyVer = if ($parts.Count -eq 3) { "$numericVer.0" } else { $numericVer }
    $versionProps += "-p:Version=$resolvedVersion"
    $versionProps += "-p:AssemblyVersion=$assemblyVer"
    $versionProps += "-p:FileVersion=$assemblyVer"
    $versionProps += "-p:InformationalVersion=$resolvedVersion"
}

# 1. Restore
if (-not $NoRestore) {
    Write-Step '1/5 Restoring NuGet packages'
    Invoke-DotNet @('restore', $solutionPath)
}
else {
    Write-Step '1/5 Skipping restore (-NoRestore)'
}

# 2. Release Build
Write-Step "2/5 Building solution ($Configuration)"
$buildArgs = @(
    'build', $solutionPath,
    '-c', $Configuration,
    '--no-restore'
) + $versionProps
Invoke-DotNet $buildArgs

# 3. Tests
if (-not $SkipTests) {
    Write-Step "3/5 Running tests ($Configuration)"
    Invoke-DotNet @(
        'test', $testProjectPath,
        '-c', $Configuration,
        '--no-build',
        '--logger', 'console;verbosity=normal'
    )
}
else {
    Write-Step '3/5 Skipping tests (-SkipTests)'
}

# 4. Publish Portable Edition
Write-Step "4/5 Publishing portable edition ($Runtime)"
if (-not (Test-Path $distDir)) {
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null
}
if (Test-Path $stageDir) {
    Remove-Item -Path $stageDir -Recurse -Force
}
if (Test-Path $zipPath) {
    Remove-Item -Path $zipPath -Force
}
if (Test-Path $shaPath) {
    Remove-Item -Path $shaPath -Force
}

$selfContainedArg = if ($isSelfContained) { 'true' } else { 'false' }
$publishArgs = @(
    'publish', $appProjectPath,
    '-c', $Configuration,
    '-r', $Runtime,
    '--self-contained', $selfContainedArg,
    '-o', $stageDir,
    '-p:DebugType=none',
    '-p:DebugSymbols=false'
) + $versionProps

if ($isSingleFile) {
    $publishArgs += '-p:PublishSingleFile=true'
    $publishArgs += '-p:IncludeNativeLibrariesForSelfExtract=true'
    $publishArgs += '-p:EnableCompressionInSingleFile=true'
}

if ($NoRestore) {
    $publishArgs += '--no-restore'
}

Invoke-DotNet $publishArgs

# Copy LICENSE and generate portable README.txt
if (Test-Path $licensePath) {
    Copy-Item -Path $licensePath -Destination (Join-Path $stageDir 'LICENSE') -Force
}

$runtimeNote = if ($isSelfContained) {
    'Self-contained build (no separate .NET runtime installation required).'
}
else {
    'Framework-dependent build (requires .NET 10 Desktop Runtime on Windows).'
}

$readmeLines = @(
    "DiskinfoGarden v$resolvedVersion ($Runtime)"
    '========================================'
    ''
    "Package Type : $flavorSuffix"
    "Runtime Note : $runtimeNote"
    ''
    'Quick Start:'
    '  1. Extract the entire ZIP archive to any local folder.'
    '  2. Run DiskinfoGarden.App.exe.'
    ''
    'Settings & Logs:'
    '  %LocalAppData%\DiskinfoGarden\settings.json'
    '  %LocalAppData%\DiskinfoGarden\logs\app-YYYYMMDD.log'
    ''
    'License:'
    '  See the LICENSE file included in this folder.'
)
$readmePath = Join-Path $stageDir 'README.txt'
[System.IO.File]::WriteAllText($readmePath, ($readmeLines -join "`r`n") + "`r`n", [System.Text.UTF8Encoding]::new($false))

# 5. Package ZIP and SHA-256 checksum
Write-Step '5/5 Creating ZIP archive and SHA-256 checksum in dist/'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stageDir,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $true
)

$hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$zipFileName = [System.IO.Path]::GetFileName($zipPath)
[System.IO.File]::WriteAllText($shaPath, "$hash  $zipFileName`r`n", [System.Text.ASCIIEncoding]::new())

if ($CleanStageDir) {
    Remove-Item -Path $stageDir -Recurse -Force
}

$stopwatch.Stop()
$zipSizeMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 2)

Write-Host ''
Write-Host 'Release build completed successfully!' -ForegroundColor Green
Write-Host "  Elapsed        : $($stopwatch.Elapsed.ToString('mm\:ss\.ff'))"
if (-not $CleanStageDir) {
    Write-Host "  Portable Dir   : $stageDir"
}
Write-Host "  ZIP Archive    : $zipPath ($zipSizeMb MB)"
Write-Host "  SHA-256 File   : $shaPath"
Write-Host "  SHA-256        : $hash"

<#
.SYNOPSIS
    Release build, test, portable publish, and ZIP packaging script for DiskinfoGarden.

.DESCRIPTION
    Executes the full release pipeline from the repository root without modifying project structure:
      1. Restore & Release build of DiskinfoGarden.sln
      2. Run xUnit test suite (DiskinfoGarden.Tests)
      3. Publish Framework-dependent (.NET 11 Desktop Runtime) portable edition of DiskinfoGarden.App
      4. Validate runtimeconfig.json and ZIP contents (no bundled .NET runtime binaries in default mode)
      5. Package portable ZIP and SHA-256 checksum into dist/

.EXAMPLE
    .\build.ps1
    Builds Release, runs all tests, publishes a framework-dependent win-x64 portable edition
    (requires .NET 11 Windows Desktop Runtime), and outputs dist\DiskinfoGarden-0.1.1-win-x64-portable.zip (+ .sha256).

.EXAMPLE
    .\build.ps1 -SelfContained
    Builds a larger self-contained single-file portable edition (bundles .NET 11 runtime).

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

    [switch]$SelfContained,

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
$isSelfContained = $SelfContained.IsPresent
$isSingleFile = $isSelfContained -and (-not $NoSingleFile.IsPresent)
$flavorSuffix = if ($isSelfContained) { 'portable-selfcontained' } else { 'portable' }
$packageName = "DiskinfoGarden-$resolvedVersion-$Runtime-$flavorSuffix"
$stageDir = Join-Path $distDir $packageName
$zipPath = Join-Path $distDir "$packageName.zip"
$shaPath = "$zipPath.sha256"

Write-Host "DiskinfoGarden Release Builder" -ForegroundColor Green
Write-Host "  Version        : $resolvedVersion"
Write-Host "  Configuration  : $Configuration"
Write-Host "  Runtime        : $Runtime"
Write-Host "  Deployment     : $(if ($isSelfContained) { 'Self-Contained (.NET 11 bundled)' } else { 'Framework-Dependent (.NET 11 Desktop Runtime required)' })"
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
    $stageExe = Join-Path $stageDir 'DiskinfoGarden.App.exe'
    $runningFromStage = @(Get-Process -Name 'DiskinfoGarden.App' -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and ($_.Path -ieq $stageExe) } catch { $false }
    })
    if ($runningFromStage.Count -gt 0) {
        throw "展開済みフォルダ ($stageDir) の DiskinfoGarden.App.exe が起動中のため更新できません。アプリを終了してから再実行してください。"
    }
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
    '-p:DebugSymbols=false',
    '-p:PublishReadyToRun=false'
) + $versionProps

if ($isSingleFile) {
    $publishArgs += '-p:PublishSingleFile=true'
    $publishArgs += '-p:IncludeNativeLibrariesForSelfExtract=true'
    $publishArgs += '-p:EnableCompressionInSingleFile=true'
}
else {
    $publishArgs += '-p:PublishSingleFile=false'
}

if ($NoRestore) {
    $publishArgs += '--no-restore'
}

Invoke-DotNet $publishArgs

# Verify Framework-dependent (.NET 11 Windows Desktop Runtime) when not self-contained
if (-not $isSelfContained) {
    $runtimeConfigPath = Join-Path $stageDir 'DiskinfoGarden.App.runtimeconfig.json'
    if (-not (Test-Path -LiteralPath $runtimeConfigPath)) {
        throw "Missing expected runtimeconfig.json: $runtimeConfigPath"
    }
    $runtimeOptions = (Get-Content -LiteralPath $runtimeConfigPath -Raw | ConvertFrom-Json).runtimeOptions
    $desktopRuntime = @($runtimeOptions.frameworks | Where-Object { $_.name -eq 'Microsoft.WindowsDesktop.App' -and $_.version -like '11.*' })
    $hasIncluded = ($runtimeOptions.PSObject.Properties.Name -contains 'includedFrameworks') -and $runtimeOptions.includedFrameworks
    if ($desktopRuntime.Count -eq 0 -or $hasIncluded) {
        throw 'Published output must target .NET 11 Windows Desktop Runtime (Framework-dependent, runtime not bundled).'
    }
}

# Copy LICENSE and generate portable README.txt
if (Test-Path $licensePath) {
    Copy-Item -Path $licensePath -Destination (Join-Path $stageDir 'LICENSE') -Force
}

$runtimeNote = if ($isSelfContained) {
    'Self-contained build (.NET 11 runtime bundled; no separate .NET runtime installation required).'
}
else {
    'Framework-dependent build (requires .NET 11 Windows Desktop Runtime x64).'
}

$readmeLines = @(
    "DiskinfoGarden $resolvedVersion ($Runtime)"
    '========================================'
    ''
    "Package Type : $flavorSuffix"
    "Runtime Note : $runtimeNote"
    ''
    'Quick Start:'
    '  1. Install .NET 11 Windows Desktop Runtime (x64) if not already installed.'
    '  2. Extract the entire ZIP archive to any local folder.'
    '  3. Run DiskinfoGarden.App.exe.'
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

# 5. Package ZIP, validate contents, and generate SHA-256 checksum
Write-Step '5/5 Creating & validating ZIP archive and SHA-256 checksum in dist/'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$stageRootFull = (Resolve-Path -LiteralPath $stageDir).Path.TrimEnd('\')
$zipArchive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in (Get-ChildItem -LiteralPath $stageRootFull -File -Recurse)) {
        $relPath = $file.FullName.Substring($stageRootFull.Length + 1).Replace('\', '/')
        $entryName = "$packageName/$relPath"
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zipArchive,
            $file.FullName,
            $entryName,
            [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
}
finally {
    $zipArchive.Dispose()
}

# Validate ZIP contents (matching AINovelGarden verification policy)
$archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $rootPrefix = "$packageName/"
    $requiredFiles = if ($isSelfContained) {
        @('DiskinfoGarden.App.exe', 'README.txt', 'LICENSE')
    }
    else {
        @(
            'DiskinfoGarden.App.exe',
            'DiskinfoGarden.App.dll',
            'DiskinfoGarden.Core.dll',
            'DiskinfoGarden.App.deps.json',
            'DiskinfoGarden.App.runtimeconfig.json',
            'README.txt',
            'LICENSE'
        )
    }

    foreach ($req in $requiredFiles) {
        $entryPath = "$rootPrefix$req"
        if ($null -eq $archive.GetEntry($entryPath)) {
            throw "Required file missing from ZIP package: $entryPath"
        }
    }

    if (-not $isSelfContained) {
        $runtimeBinaries = @('coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'System.Private.CoreLib.dll')
        $bundledRuntime = @($archive.Entries | Where-Object { $_.Name -in $runtimeBinaries })
        if ($bundledRuntime.Count -gt 0) {
            throw "Unexpected .NET runtime binaries bundled in framework-dependent ZIP: $(($bundledRuntime | ForEach-Object { $_.Name }) -join ', ')"
        }
    }
}
finally {
    $archive.Dispose()
}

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

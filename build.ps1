<#
.SYNOPSIS
    Release build, test, portable publish, and ZIP packaging script for DiskinfoGarden.

.DESCRIPTION
    Executes the full release pipeline from the repository root:
      1. Restore & Release build of DiskinfoGarden.sln
      2. Run xUnit test suite (DiskinfoGarden.Tests)
      3. Publish launcher (DiskinfoGarden.exe) + Framework-dependent (.NET 11) WPF app under app/versions/<version>/
      4. Validate runtimeconfig.json and ZIP contents (no bundled .NET runtime binaries in default mode)
      5. Package portable ZIP and SHA-256 checksum into dist/

    Output structure:
      DiskinfoGarden-<version>-win-x64-portable/
      ├── DiskinfoGarden.exe
      ├── app.ico
      ├── LICENSE
      ├── README.md
      └── app/
          └── versions/
              └── <version>/
                  ├── DiskinfoGarden.App.exe
                  ├── DiskinfoGarden.App.dll
                  ├── DiskinfoGarden.Core.dll
                  └── (dependencies & JSON configs)

.EXAMPLE
    .\build.ps1
    Builds Release, runs all tests, publishes a framework-dependent win-x64 portable edition
    (requires .NET 11 Windows Desktop Runtime), and outputs dist\DiskinfoGarden-0.1.1-win-x64-portable.zip (+ .sha256).

.EXAMPLE
    .\build.ps1 -SelfContained
    Builds a larger self-contained portable edition (bundles .NET 11 runtime).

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
$launcherProjectPath = Join-Path $repoRoot 'src\DiskinfoGarden.Launcher\DiskinfoGarden.Launcher.csproj'
$testProjectPath = Join-Path $repoRoot 'tests\DiskinfoGarden.Tests\DiskinfoGarden.Tests.csproj'
$iconSourcePath = Join-Path $repoRoot 'src\DiskinfoGarden.App\Assets\app.ico'
$readmeSourcePath = Join-Path $repoRoot 'README.md'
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
$isAppSingleFile = $isSelfContained -and (-not $NoSingleFile.IsPresent)
$flavorSuffix = if ($isSelfContained) { 'portable-selfcontained' } else { 'portable' }
$packageName = "DiskinfoGarden-$resolvedVersion-$Runtime-$flavorSuffix"
$stageDir = Join-Path $distDir $packageName
$appVersionDir = Join-Path $stageDir "app\versions\$resolvedVersion"
$launcherTempDir = Join-Path $distDir (".launcher-stage-" + [guid]::NewGuid().ToString('N'))
$zipPath = Join-Path $distDir "$packageName.zip"
$shaPath = "$zipPath.sha256"

Write-Host "DiskinfoGarden Release Builder" -ForegroundColor Green
Write-Host "  Version        : $resolvedVersion"
Write-Host "  Configuration  : $Configuration"
Write-Host "  Runtime        : $Runtime"
Write-Host "  Deployment     : $(if ($isSelfContained) { 'Self-Contained (.NET 11 bundled)' } else { 'Framework-Dependent (.NET 11 Desktop Runtime required)' })"
Write-Host "  Layout         : Launcher (DiskinfoGarden.exe) + app/versions/$resolvedVersion/"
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

# 4. Publish Portable Edition (Launcher + app/versions/<version>/)
Write-Step "4/5 Publishing portable edition ($Runtime)"
if (-not (Test-Path $distDir)) {
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null
}
if (Test-Path $stageDir) {
    $stagePrefix = (Resolve-Path -LiteralPath $stageDir).Path.TrimEnd('\') + '\'
    $runningFromStage = @(Get-Process -Name 'DiskinfoGarden', 'DiskinfoGarden.App' -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and $_.Path.StartsWith($stagePrefix, [System.StringComparison]::OrdinalIgnoreCase) } catch { $false }
    })
    if ($runningFromStage.Count -gt 0) {
        throw "展開済みフォルダ ($stageDir) の DiskinfoGarden が起動中のため更新できません。アプリを終了してから再実行してください。"
    }
    Remove-Item -Path $stageDir -Recurse -Force
}
if (Test-Path $zipPath) {
    Remove-Item -Path $zipPath -Force
}
if (Test-Path $shaPath) {
    Remove-Item -Path $shaPath -Force
}

New-Item -ItemType Directory -Path $appVersionDir -Force | Out-Null
New-Item -ItemType Directory -Path $launcherTempDir -Force | Out-Null

try {
    $selfContainedArg = if ($isSelfContained) { 'true' } else { 'false' }

    # 4a. Publish WPF application into app/versions/<version>/
    $appPublishArgs = @(
        'publish', $appProjectPath,
        '-c', $Configuration,
        '-r', $Runtime,
        '--self-contained', $selfContainedArg,
        '-o', $appVersionDir,
        '-p:DebugType=none',
        '-p:DebugSymbols=false',
        '-p:PublishReadyToRun=false'
    ) + $versionProps

    if ($isAppSingleFile) {
        $appPublishArgs += '-p:PublishSingleFile=true'
        $appPublishArgs += '-p:IncludeNativeLibrariesForSelfExtract=true'
        $appPublishArgs += '-p:EnableCompressionInSingleFile=true'
    }
    else {
        $appPublishArgs += '-p:PublishSingleFile=false'
    }

    if ($NoRestore) {
        $appPublishArgs += '--no-restore'
    }

    Invoke-DotNet $appPublishArgs

    # 4b. Publish lightweight single-file launcher (DiskinfoGarden.exe)
    $launcherPublishArgs = @(
        'publish', $launcherProjectPath,
        '-c', $Configuration,
        '-r', $Runtime,
        '--self-contained', $selfContainedArg,
        '-o', $launcherTempDir,
        '-p:PublishSingleFile=true',
        '-p:EnableSingleFileAnalyzer=false',
        '-p:DebugType=none',
        '-p:DebugSymbols=false',
        '-p:PublishReadyToRun=false'
    ) + $versionProps

    if ($isSelfContained) {
        $launcherPublishArgs += '-p:IncludeNativeLibrariesForSelfExtract=true'
        $launcherPublishArgs += '-p:EnableCompressionInSingleFile=true'
    }

    if ($NoRestore) {
        $launcherPublishArgs += '--no-restore'
    }

    Invoke-DotNet $launcherPublishArgs

    $launcherExePath = Join-Path $launcherTempDir 'DiskinfoGarden.exe'
    if (-not (Test-Path -LiteralPath $launcherExePath)) {
        throw "Launcher executable not found: $launcherExePath"
    }
    Copy-Item -LiteralPath $launcherExePath -Destination (Join-Path $stageDir 'DiskinfoGarden.exe') -Force
}
finally {
    if (Test-Path -LiteralPath $launcherTempDir) {
        Remove-Item -LiteralPath $launcherTempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# Verify Framework-dependent (.NET 11 Windows Desktop Runtime) when not self-contained
if (-not $isSelfContained) {
    $runtimeConfigPath = Join-Path $appVersionDir 'DiskinfoGarden.App.runtimeconfig.json'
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

# Copy root-level app.ico, README.md, and LICENSE
if (Test-Path -LiteralPath $iconSourcePath) {
    Copy-Item -LiteralPath $iconSourcePath -Destination (Join-Path $stageDir 'app.ico') -Force
}
if (Test-Path -LiteralPath $readmeSourcePath) {
    Copy-Item -LiteralPath $readmeSourcePath -Destination (Join-Path $stageDir 'README.md') -Force
}
if (Test-Path -LiteralPath $licensePath) {
    Copy-Item -LiteralPath $licensePath -Destination (Join-Path $stageDir 'LICENSE') -Force
}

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
    $appPrefix = "${rootPrefix}app/versions/$resolvedVersion/"
    $requiredEntries = @(
        "${rootPrefix}DiskinfoGarden.exe",
        "${rootPrefix}app.ico",
        "${rootPrefix}README.md",
        "${rootPrefix}LICENSE",
        "${appPrefix}DiskinfoGarden.App.exe"
    )
    if (-not $isSelfContained) {
        $requiredEntries += @(
            "${appPrefix}DiskinfoGarden.App.dll",
            "${appPrefix}DiskinfoGarden.Core.dll",
            "${appPrefix}DiskinfoGarden.App.deps.json",
            "${appPrefix}DiskinfoGarden.App.runtimeconfig.json"
        )
    }

    foreach ($entryPath in $requiredEntries) {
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

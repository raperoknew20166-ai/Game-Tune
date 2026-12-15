[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$FrameworkDependent,
    [string]$OutputDirectory,
    [string]$PresentMonAssetDirectory,
    [string]$MaintenanceOutputDirectory
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$localDotnet = Join-Path $projectRoot '.sdk/dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { 'dotnet' }
$outputDir = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory, $projectRoot) } else {
    Join-Path $projectRoot $(if ($FrameworkDependent) { 'artifacts/win-x64-framework' } else { 'artifacts/win-x64' })
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
if (Test-Path -LiteralPath $localDotnet) {
    $env:DOTNET_CLI_HOME = Join-Path $projectRoot '.sdk'
    $env:NUGET_PACKAGES = Join-Path $projectRoot '.sdk/nuget'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
}

function Invoke-Dotnet([string[]]$Arguments) {
    & $dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed with exit code $LASTEXITCODE." }
}

Push-Location -LiteralPath $projectRoot
try {
    if (!$SkipTests) {
        Invoke-Dotnet @('build', 'GameTune.slnx', '--configuration', 'Release', '-m:1', '-p:UseSharedCompilation=false')
        Invoke-Dotnet @('run', '--project', 'tests/GameTune.Tests', '--configuration', 'Release', '--no-build')
        Invoke-Dotnet @('run', '--project', 'tests/GameTune.Transactions.Tests', '--configuration', 'Release', '--no-build')
        Invoke-Dotnet @('run', '--project', 'tests/GameTune.Benchmarks.Tests', '--configuration', 'Release', '--no-build')
        Invoke-Dotnet @('run', '--project', 'tests/GameTune.Advisors.Tests', '--configuration', 'Release', '--no-build')
        Invoke-Dotnet @('run', '--project', 'tests/GameTune.Network.Tests', '--configuration', 'Release', '--no-build')
        Invoke-Dotnet @('run', '--project', 'tests/GameTune.Optimization.Tests', '--configuration', 'Release', '--no-build')
        Invoke-Dotnet @('run', '--project', 'tests/GameTune.Recovery.Tests', '--configuration', 'Release', '--no-build')
        Invoke-Dotnet @('run', '--project', 'src/GameTune.Windows/ReadOnlyTests', '--configuration', 'Release', '--no-build')
        foreach ($suite in 'GameTune.CopiedPower.Tests','GameTune.Frames.Tests','GameTune.Gpu.Tests',
            'GameTune.Maintenance.Tests','GameTune.Startup.Tests','GameTune.SystemTools.Tests','GameTune.Telemetry.Tests',
            'GameTune.Tuning.Tests','GameTune.Monitor.Tests','GameTune.Hardware.Tests') {
            Invoke-Dotnet @('run', '--project', "tests/$suite", '--configuration', 'Release', '--no-build')
        }
    }
    $selfContained = (!$FrameworkDependent).ToString().ToLowerInvariant()
    $publishArgs = @(
        'publish', 'src/GameTune.App', '--configuration', 'Release', '--runtime', 'win-x64',
        '--self-contained', $selfContained, "-p:PublishSingleFile=$selfContained",
        "-p:IncludeNativeLibrariesForSelfExtract=$selfContained", '-m:1', '-p:UseSharedCompilation=false',
        '--output', $outputDir
    )
    Invoke-Dotnet $publishArgs
    $optional = [ordered]@{}
    if ($PresentMonAssetDirectory) {
        $inputDir = [IO.Path]::GetFullPath($PresentMonAssetDirectory, $projectRoot)
        $presentMonFile = 'PresentMon-2.6.0-x64.exe'
        $licenseFile = 'LICENSE-PresentMon.txt'
        $pins = [ordered]@{
            $presentMonFile = 'b2a706bc6ad475749e3b7e3409263aa1e6906d45bdcf993f6dbc0f660188f1af'
            $licenseFile = '4c949341b1893c8c6ad82f7fb4eedf622cd1fd9c22a9af8f19b2dac19d1947b6'
        }
        foreach ($name in $pins.Keys) {
            $actual = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $inputDir $name)).Hash.ToLowerInvariant()
            if ($actual -ne $pins[$name]) { throw "Pinned PresentMon file failed verification: $name" }
        }
        $presentMonDir = Join-Path $outputDir 'PresentMon'
        New-Item -ItemType Directory -Force -Path $presentMonDir | Out-Null
        foreach ($name in $pins.Keys) {
            Copy-Item -LiteralPath (Join-Path $inputDir $name) -Destination (Join-Path $presentMonDir $name)
            $optional["PresentMon/$name"] = $pins[$name]
        }
    }
    if ($MaintenanceOutputDirectory) {
        $worker = 'GameTune.Maintenance.Worker.exe'
        $helper = Join-Path $projectRoot "src/GameTune.Maintenance.Worker/bin/x64/Release/$worker"
        $helperDir = [IO.Path]::GetFullPath($MaintenanceOutputDirectory, $projectRoot).TrimEnd('\', '/')
        $appDir = $outputDir.TrimEnd('\', '/')
        if ($helperDir.Equals($appDir, [StringComparison]::OrdinalIgnoreCase) -or
            $helperDir.StartsWith($appDir + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Place the test-only native worker outside the portable app package.'
        }
        New-Item -ItemType Directory -Force -Path $helperDir | Out-Null
        $copy = Join-Path $helperDir $worker
        Copy-Item -LiteralPath $helper -Destination $copy
        $workerHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $copy).Hash.ToLowerInvariant()
        "$workerHash  $worker" | Set-Content -Encoding ascii -LiteralPath (Join-Path $helperDir 'SHA256SUMS.txt')
    }
    $hash = Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $outputDir 'GameTune.exe')
    $lines = @("$($hash.Hash.ToLowerInvariant())  GameTune.exe")
    $lines += @($optional.GetEnumerator() | ForEach-Object { "$($_.Value)  $($_.Key)" })
    $lines | Set-Content -Encoding ascii -LiteralPath (Join-Path $outputDir 'SHA256SUMS.txt')
    if (!$FrameworkDependent) {
        & (Join-Path $PSScriptRoot 'package-metadata.ps1') -ProjectRoot $projectRoot -OutputDir $outputDir -ExecutableHash $hash.Hash -OptionalFiles $optional
    }
    $hash
}
finally {
    Pop-Location
}

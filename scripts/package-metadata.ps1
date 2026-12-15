[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ProjectRoot,
    [Parameter(Mandatory)][string]$OutputDir,
    [Parameter(Mandatory)][string]$ExecutableHash,
    [System.Collections.IDictionary]$OptionalFiles = @{}
)

$ErrorActionPreference = 'Stop'
$assetPath = Join-Path $ProjectRoot 'src/GameTune.App/obj/project.assets.json'
$assets = Get-Content -Raw -LiteralPath $assetPath | ConvertFrom-Json
$packageRoots = $assets.packageFolders.PSObject.Properties.Name
$downloadDependencies = $assets.project.frameworks.PSObject.Properties.Value.downloadDependencies
$packNames = @('Microsoft.NETCore.App.Runtime.win-x64', 'Microsoft.WindowsDesktop.App.Runtime.win-x64')
$noticePath = Join-Path $OutputDir 'notices'
New-Item -ItemType Directory -Force -Path $noticePath | Out-Null

$components = foreach ($packName in $packNames) {
    $pin = @($downloadDependencies | Where-Object name -EQ $packName)
    if ($pin.Count -ne 1 -or $pin[0].version -notmatch '^\[([^,]+), \1\]$') {
        throw "Expected one exact runtime version for $packName."
    }
    $version = $Matches[1]
    $packageId = $packName.ToLowerInvariant()
    $fileName = "$packageId.$version.nupkg"
    $packageFile = $packageRoots | ForEach-Object {
        Join-Path $_ "$packageId/$version/$fileName"
    } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (!$packageFile) { throw "Package archive for $packName could not be found." }

    $packDirectory = Split-Path -Parent $packageFile
    Get-ChildItem -LiteralPath $packDirectory -File |
        Where-Object Name -Match '^(LICENSE|THIRD.PARTY.NOTICES)' |
        ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $noticePath "$packName-$($_.Name)") }

    $digest = (Get-FileHash -LiteralPath $packageFile -Algorithm SHA256).Hash.ToLowerInvariant()
    $packageReference = "pkg:nuget/$packName@$version"
    [ordered]@{
        type = 'framework'
        'bom-ref' = $packageReference
        publisher = 'Microsoft'
        name = $packName
        version = $version
        purl = $packageReference
        hashes = @(@{ alg = 'SHA-256'; content = $digest })
        licenses = @(@{ license = @{ id = 'MIT' } })
        externalReferences = @(@{ type = 'distribution'; url = "https://api.nuget.org/v3-flatcontainer/$packageId/$version/$fileName" })
    }
}

if ($OptionalFiles.Contains('PresentMon/PresentMon-2.6.0-x64.exe')) {
    $components = @($components) + @([ordered]@{
        type = 'application'; 'bom-ref' = 'PresentMon@2.6.0'; name = 'PresentMon'; version = '2.6.0'; publisher = 'Intel Corporation'
        hashes = @(@{ alg = 'SHA-256'; content = $OptionalFiles['PresentMon/PresentMon-2.6.0-x64.exe'] })
        licenses = @(@{ license = @{ id = 'MIT' } })
        externalReferences = @(@{ type = 'distribution'; url = 'https://github.com/GameTechDev/PresentMon/releases/tag/v2.6.0' })
    })
}
[xml]$buildProperties = Get-Content -Raw -LiteralPath (Join-Path $ProjectRoot 'Directory.Build.props')
$appVersion = $buildProperties.Project.PropertyGroup.Version
$appRef = "GameTune@$appVersion"
$bom = [ordered]@{
    bomFormat = 'CycloneDX'
    specVersion = '1.6'
    version = 1
    metadata = @{
        component = @{
            type = 'application'
            'bom-ref' = $appRef
            name = 'GameTune'
            version = $appVersion
            hashes = @(@{ alg = 'SHA-256'; content = $ExecutableHash.ToLowerInvariant() })
        }
    }
    components = @($components)
    dependencies = @(
        @{ ref = $appRef; dependsOn = @($components | ForEach-Object { $_['bom-ref'] }) }
    )
}
$bom | ConvertTo-Json -Depth 12 | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $OutputDir 'GameTune.cdx.json')

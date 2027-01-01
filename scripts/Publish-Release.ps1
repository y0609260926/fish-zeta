param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [string]$BuildVersion = "",

    [string]$TagName = "",

    [string]$Repo = "y0609260926/fish-zeta",

    [string]$ReleaseNotes = "",

    [string]$ReleaseNotesFile = "",

    [string[]]$PreviousManifestPaths = @(),

    [string]$PreviousManifestsDir = "",

    [switch]$FrameworkDependent,

    [switch]$SelfContained,

    [switch]$SkipBootstrapper,

    [switch]$ContinuousIntegrationBuild,

    [switch]$NoRestore,

    [switch]$SkipAnalyzers,

    [switch]$SkipConcertanteBuild,

    [switch]$SkipPrecursorEngineBuild,

    [string]$DownloadBaseUrl = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Get-ProjectPropertyValue([xml]$ProjectXml, [string]$PropertyName) {
    foreach ($pg in $ProjectXml.Project.PropertyGroup) {
        $prop = $pg.PSObject.Properties[$PropertyName]
        if ($null -ne $prop -and $null -ne $prop.Value) {
            $val = [string]$prop.Value
            if (-not [string]::IsNullOrWhiteSpace($val)) {
                return $val.Trim()
            }
        }
    }
    return ""
}

function ConvertTo-AppleBuildTuple([string]$Raw) {
    if ([string]::IsNullOrWhiteSpace($Raw)) {
        return $null
    }
    $trimmed = $Raw.Trim()
    if ($trimmed -notmatch '^(\d+)([A-Za-z]+)(\d+)([A-Za-z]?)$') {
        return $null
    }
    $major = 0
    $build = 0
    if (-not [int]::TryParse($Matches[1], [ref]$major) -or $major -lt 0) {
        return $null
    }
    if (-not [int]::TryParse($Matches[3], [ref]$build) -or $build -lt 0) {
        return $null
    }
    $minor = $Matches[2].ToUpperInvariant()
    $suffix = $Matches[4].ToLowerInvariant()
    return [pscustomobject]@{
        Major      = $major
        Minor      = $minor
        Build      = $build
        Suffix     = $suffix
        Normalized = "$($Matches[1])$minor$($Matches[3])$suffix"
    }
}

function Compare-AppleBuildVersion([string]$Left, [string]$Right) {
    $l = ConvertTo-AppleBuildTuple $Left
    $r = ConvertTo-AppleBuildTuple $Right
    if ($null -eq $l -or $null -eq $r) {
        return $null
    }

    $cmp = $l.Major.CompareTo($r.Major)
    if ($cmp -ne 0) { return $cmp }

    $cmp = $l.Minor.Length.CompareTo($r.Minor.Length)
    if ($cmp -ne 0) { return $cmp }

    $cmp = [string]::Compare($l.Minor, $r.Minor, [System.StringComparison]::Ordinal)
    if ($cmp -ne 0) { return $cmp }

    $cmp = $l.Build.CompareTo($r.Build)
    if ($cmp -ne 0) { return $cmp }

    return [string]::Compare($l.Suffix, $r.Suffix, [System.StringComparison]::Ordinal)
}

function Get-JsonPropertyValue($Object, [string]$PropertyName) {
    if ($null -eq $Object) {
        return $null
    }
    $prop = $Object.PSObject.Properties[$PropertyName]
    if ($null -eq $prop) {
        return $null
    }
    return $prop.Value
}

$cleanVersion = $Version.Trim().TrimStart('v', 'V')
if ($cleanVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must follow Major.Minor.Patch format (e.g. 1.0.1). Got: '$Version'"
}

$resolvedTag = if (-not [string]::IsNullOrWhiteSpace($TagName)) { $TagName.Trim() } else { "v$cleanVersion" }
if ($resolvedTag -notmatch '^[A-Za-z0-9._-]+$') {
    throw "TagName contains invalid characters. Expected [A-Za-z0-9._-]+. Got: '$resolvedTag'"
}

$isCiBuild = $ContinuousIntegrationBuild.IsPresent -or ($env:GITHUB_ACTIONS -eq 'true')
$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "src\FishZeta\FishZeta.csproj"
$bootstrapperProjectPath = Join-Path $repoRoot "src\FishZeta.Bootstrapper\FishZeta.Bootstrapper.csproj"
$outputRoot = Join-Path $repoRoot "artifacts\release"
$publishDir = Join-Path $outputRoot "publish-$cleanVersion"
$bootstrapperBuildDir = Join-Path $outputRoot "bootstrapper-$cleanVersion"
$launcherOutPath = Join-Path $outputRoot "FishZetaLauncher.exe"
$assetName = "FishZeta-$resolvedTag-win-x64.zip"
$zipPath = Join-Path $outputRoot $assetName
$manifestPath = Join-Path $outputRoot "update-manifest.json"
$filesManifestPath = Join-Path $outputRoot "files-manifest.json"
$notesOutPath = Join-Path $outputRoot "release-notes.md"

if (-not (Test-Path $projectPath)) {
    throw "Project file not found: $projectPath"
}

$cleanBuildVersion = $BuildVersion.Trim()
if ([string]::IsNullOrWhiteSpace($cleanBuildVersion)) {
    [xml]$csprojXml = Get-Content -Path $projectPath -Raw -Encoding UTF8
    $csprojVer = Get-ProjectPropertyValue $csprojXml "Version"
    $csprojBuild = Get-ProjectPropertyValue $csprojXml "AppBuildVersion"
    if ($csprojVer -ceq $cleanVersion -and -not [string]::IsNullOrWhiteSpace($csprojBuild)) {
        $cleanBuildVersion = $csprojBuild
    } elseif (-not [string]::IsNullOrWhiteSpace($csprojVer) -and $csprojVer -cne $cleanVersion) {
        throw "BuildVersion was not specified and FishZeta.csproj <Version> ('$csprojVer') does not match '$cleanVersion'. Pass -BuildVersion explicitly or update FishZeta.csproj."
    }
}

if ([string]::IsNullOrWhiteSpace($cleanBuildVersion)) {
    throw "BuildVersion is required (pass -BuildVersion or set <AppBuildVersion> in FishZeta.csproj matching version '$cleanVersion')."
}

$parsedBuild = ConvertTo-AppleBuildTuple $cleanBuildVersion
if ($null -eq $parsedBuild) {
    throw "BuildVersion must follow Apple firmware build format (e.g. 26A102 or 26A102a). Got: '$cleanBuildVersion'"
}
$cleanBuildVersion = $parsedBuild.Normalized

if (Test-Path $publishDir) {
    Remove-Item -Recurse -Force $publishDir
}
New-Item -ItemType Directory -Force -Path $outputRoot | Out-Null

# Clean stale patch archives from previous local runs.
Get-ChildItem -Path $outputRoot -Filter "FishZeta-patch-*.zip" -ErrorAction SilentlyContinue | Remove-Item -Force

$builtConcertanteDll = Join-Path $repoRoot "src\FishZeta.Concertante\bin\Release\x64\FishZeta.Concertante.dll"
if ($SkipConcertanteBuild) {
    if (-not (Test-Path -LiteralPath $builtConcertanteDll) -or (Get-Item -LiteralPath $builtConcertanteDll).Length -le 0) {
        throw "Prebuilt native desktop filter DLL not found or empty: $builtConcertanteDll"
    }
    Write-Host "Reusing prebuilt native desktop filter DLL: $builtConcertanteDll"
} else {
    $buildConcertanteScript = Join-Path $PSScriptRoot "Build-Concertante.ps1"
    if (-not (Test-Path -LiteralPath $buildConcertanteScript)) {
        throw "Required native build script not found: $buildConcertanteScript"
    }
    Write-Host "Building native desktop filter DLL (FishZeta.Concertante.dll, Release x64)..."
    & $buildConcertanteScript -Configuration Release
    if ($LASTEXITCODE -ne 0) {
        throw "Build-Concertante.ps1 failed with exit code $LASTEXITCODE."
    }
}

$builtPrecursorEngineDll = Join-Path $repoRoot "src\Fish.Precursor.Engine\bin\Release\x64\Fish.Precursor.Engine.dll"
if ($SkipPrecursorEngineBuild) {
    if (-not (Test-Path -LiteralPath $builtPrecursorEngineDll) -or (Get-Item -LiteralPath $builtPrecursorEngineDll).Length -le 0) {
        throw "Prebuilt native telemetry engine DLL not found or empty: $builtPrecursorEngineDll"
    }
    Write-Host "Reusing prebuilt native telemetry engine DLL: $builtPrecursorEngineDll"
} else {
    $buildPrecursorScript = Join-Path $PSScriptRoot "Build-PrecursorEngine.ps1"
    if (-not (Test-Path -LiteralPath $buildPrecursorScript)) {
        throw "Required native build script not found: $buildPrecursorScript"
    }
    Write-Host "Building native telemetry engine DLL (Fish.Precursor.Engine.dll, Release x64)..."
    & $buildPrecursorScript -Configuration Release
    if ($LASTEXITCODE -ne 0) {
        throw "Build-PrecursorEngine.ps1 failed with exit code $LASTEXITCODE."
    }
}

$isSelfContained = $SelfContained.IsPresent -and -not $FrameworkDependent.IsPresent
$selfContainedFlag = if ($isSelfContained) { "true" } else { "false" }
$deploymentMode = if ($isSelfContained) { "self-contained" } else { "framework-dependent" }
Write-Host "Publishing FishZeta $cleanVersion ($cleanBuildVersion) (win-x64, mode=$deploymentMode)..."

$publishArgs = @(
    "publish", $projectPath,
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", $selfContainedFlag,
    "-p:Version=$cleanVersion",
    "-p:AppBuildVersion=$cleanBuildVersion",
    "-p:PublishSingleFile=true",
    "-p:DebugType=None",
    "-p:DebugSymbols=false",
    "-o", $publishDir
)
if ($NoRestore) {
    $publishArgs += "--no-restore"
}
if ($SkipAnalyzers) {
    $publishArgs += "-p:RunAnalyzers=false"
}
if ($isCiBuild) {
    $publishArgs += "-p:ContinuousIntegrationBuild=true"
}
& dotnet @publishArgs

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$publishedConcertanteDll = Join-Path $publishDir "FishZeta.Concertante.dll"
if (-not (Test-Path -LiteralPath $publishedConcertanteDll)) {
    throw "Expected native desktop filter DLL missing from publish output: FishZeta.Concertante.dll"
}

foreach ($requiredPrecursorDll in @("Fish.Precursor.Engine.dll", "Fish.Precursor.Kernel.dll", "Fish.Precursor.EngineRender.dll", "Fish.Precursor.Promoter.dll")) {
    if (-not (Test-Path -LiteralPath (Join-Path $publishDir $requiredPrecursorDll))) {
        throw "Expected Precursor module missing from publish output: $requiredPrecursorDll"
    }
}

foreach ($forbiddenFile in @("FishZeta.dll", "FishZeta.runtimeconfig.json", "FishZeta.deps.json")) {
    if (Test-Path -LiteralPath (Join-Path $publishDir $forbiddenFile)) {
        throw "Unexpected loose file in single-file publish output: $forbiddenFile"
    }
}

if (Test-Path $zipPath) {
    Remove-Item -Force $zipPath
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
Write-Host "Creating full portable archive: $zipPath"
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $publishDir,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)

function Get-FastSha256Hex([string]$Path) {
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        return [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant()
    } finally {
        $stream.Dispose()
    }
}

$fileInfo = Get-Item $zipPath
$sha256 = Get-FastSha256Hex $zipPath

# Build per-file SHA-256 index for current release (used by future releases to compute delta patches).
Write-Host "Indexing published files for delta patch generation..."
$currentFilesMap = [ordered]@{}
$fullPublishRoot = (Resolve-Path $publishDir).Path
$publishedFiles = Get-ChildItem -Path $publishDir -File -Recurse | Sort-Object FullName
foreach ($f in $publishedFiles) {
    $rel = [System.IO.Path]::GetRelativePath($fullPublishRoot, $f.FullName).Replace('\', '/')
    $currentFilesMap[$rel] = Get-FastSha256Hex $f.FullName
}

$filesManifest = [ordered]@{
    version      = $cleanVersion
    buildVersion = $cleanBuildVersion
    files        = $currentFilesMap
}

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[System.IO.File]::WriteAllText($filesManifestPath, ($filesManifest | ConvertTo-Json -Depth 5) + "`n", $utf8NoBom)

$releasePageUrl = "https://github.com/$Repo/releases/tag/$resolvedTag"
$baseDownloadPrefix = if (-not [string]::IsNullOrWhiteSpace($DownloadBaseUrl)) {
    $DownloadBaseUrl.TrimEnd('/')
} else {
    "https://github.com/$Repo/releases/download/$resolvedTag"
}
$downloadUrl = "$baseDownloadPrefix/$assetName"

# Generate file-level delta patches against up to 3 most recent strictly older releases.
$patches = [System.Collections.Generic.List[object]]::new()
$seenManifestPaths = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
$candidateFiles = [System.Collections.Generic.List[string]]::new()

foreach ($p in ($PreviousManifestPaths | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })) {
    if (-not (Test-Path -LiteralPath $p)) {
        Write-Warning "Previous files-manifest not found, skipping: $p"
        continue
    }
    $resolvedPrev = (Resolve-Path -LiteralPath $p).Path
    if ($seenManifestPaths.Add($resolvedPrev)) {
        $candidateFiles.Add($resolvedPrev)
    }
}

if (-not [string]::IsNullOrWhiteSpace($PreviousManifestsDir)) {
    if (Test-Path -LiteralPath $PreviousManifestsDir) {
        Get-ChildItem -LiteralPath $PreviousManifestsDir -Filter "*.json" -File | Sort-Object Name | ForEach-Object {
            $resolvedPrev = $_.FullName
            if ($seenManifestPaths.Add($resolvedPrev)) {
                $candidateFiles.Add($resolvedPrev)
            }
        }
    } else {
        Write-Warning "PreviousManifestsDir not found, skipping: $PreviousManifestsDir"
    }
}

$parsedCandidates = [System.Collections.Generic.List[object]]::new()
$seenFromBuilds = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)

foreach ($prevPath in $candidateFiles) {
    try {
        $prevObj = Get-Content -LiteralPath $prevPath -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        Write-Warning "Failed to parse previous files-manifest '$prevPath': $($_.Exception.Message)"
        continue
    }

    $rawFromBuild = Get-JsonPropertyValue $prevObj "buildVersion"
    $rawFromVersion = Get-JsonPropertyValue $prevObj "version"
    $fromBuildTuple = ConvertTo-AppleBuildTuple $(if ($null -ne $rawFromBuild) { [string]$rawFromBuild } else { "" })
    if ($null -eq $fromBuildTuple) {
        Write-Warning "Skipping previous files-manifest with missing or invalid buildVersion: $prevPath"
        continue
    }

    $fromBuild = $fromBuildTuple.Normalized
    $fromVersion = if ($null -ne $rawFromVersion) { [string]$rawFromVersion } else { "" }

    $cmp = Compare-AppleBuildVersion $fromBuild $cleanBuildVersion
    if ($null -eq $cmp -or $cmp -ge 0) {
        Write-Host "Skipping files-manifest for $fromBuild (not older than $cleanBuildVersion)."
        continue
    }

    if (-not $seenFromBuilds.Add($fromBuild)) {
        continue
    }

    $parsedCandidates.Add([pscustomobject]@{
        Path        = $prevPath
        FromBuild   = $fromBuild
        FromVersion = $fromVersion
        FilesObj    = (Get-JsonPropertyValue $prevObj "files")
    })
}

# Sort strictly older candidates by build version descending (newest first).
$sortedCandidates = @($parsedCandidates.ToArray())
if ($sortedCandidates.Length -gt 1) {
    [Array]::Sort($sortedCandidates, [System.Comparison[object]]{
        param($a, $b)
        return (Compare-AppleBuildVersion $b.FromBuild $a.FromBuild)
    })
}

foreach ($candidate in $sortedCandidates) {
    if ($patches.Count -ge 3) { break }

    $fromBuild = $candidate.FromBuild
    $fromVersion = $candidate.FromVersion
    $prevFilesTable = @{}
    if ($null -ne $candidate.FilesObj) {
        foreach ($prop in $candidate.FilesObj.PSObject.Properties) {
            $prevFilesTable[$prop.Name] = [string]$prop.Value
        }
    }

    $changedFiles = [System.Collections.Generic.List[string]]::new()
    foreach ($rel in $currentFilesMap.Keys) {
        if (-not $prevFilesTable.ContainsKey($rel) -or $prevFilesTable[$rel] -ine $currentFilesMap[$rel]) {
            $changedFiles.Add($rel)
        }
    }

    $deletedFiles = [System.Collections.Generic.List[string]]::new()
    foreach ($prevRel in $prevFilesTable.Keys) {
        if (-not $currentFilesMap.Contains($prevRel)) {
            $deletedFiles.Add($prevRel)
        }
    }

    if ($changedFiles.Count -eq 0 -and $deletedFiles.Count -eq 0) {
        Write-Host "No file differences vs $fromBuild; skipping patch."
        continue
    }

    $patchAssetName = "FishZeta-patch-$fromBuild-to-$cleanBuildVersion.zip"
    $patchZipPath = Join-Path $outputRoot $patchAssetName
    if (Test-Path -LiteralPath $patchZipPath) {
        Remove-Item -Force -LiteralPath $patchZipPath
    }

    $patchZip = [System.IO.Compression.ZipFile]::Open($patchZipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($rel in $changedFiles) {
            $srcFile = Join-Path $publishDir ($rel.Replace('/', '\'))
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $patchZip,
                $srcFile,
                $rel,
                [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally {
        $patchZip.Dispose()
    }

    $patchInfo = Get-Item -LiteralPath $patchZipPath
    if ($patchInfo.Length -ge ($fileInfo.Length * 0.85)) {
        Write-Host "Delta patch $patchAssetName ($([Math]::Round($patchInfo.Length / 1MB, 2)) MB) is >= 85% of full archive; discarding patch."
        Remove-Item -Force -LiteralPath $patchZipPath
        continue
    }

    $patchSha256 = Get-FastSha256Hex $patchZipPath
    Write-Host "Generated delta patch: $patchAssetName ($([Math]::Round($patchInfo.Length / 1MB, 2)) MB, changed=$($changedFiles.Count), deleted=$($deletedFiles.Count))"

    $patches.Add([ordered]@{
        fromVersion      = $fromVersion
        fromBuildVersion = $fromBuild
        assetName        = $patchAssetName
        downloadUrl      = "$baseDownloadPrefix/$patchAssetName"
        sha256           = $patchSha256
        sizeBytes        = $patchInfo.Length
        deletedFiles     = @($deletedFiles)
    })
}

$notesText = $ReleaseNotes
if ([string]::IsNullOrWhiteSpace($notesText) -and -not [string]::IsNullOrWhiteSpace($ReleaseNotesFile) -and (Test-Path $ReleaseNotesFile)) {
    $notesText = Get-Content -Path $ReleaseNotesFile -Raw -Encoding UTF8
}
if ([string]::IsNullOrWhiteSpace($notesText)) {
    $getNotesScript = Join-Path $PSScriptRoot "Get-ReleaseNotes.ps1"
    if (Test-Path -LiteralPath $getNotesScript) {
        $resolvedNotes = & $getNotesScript -Version $cleanVersion -BuildVersion $cleanBuildVersion -TagName $resolvedTag
        $notesText = $resolvedNotes.Notes
        Write-Host "Release notes resolved via Get-ReleaseNotes.ps1 (source=$($resolvedNotes.Source))."
    }
}
if ([string]::IsNullOrWhiteSpace($notesText)) {
    $notesText = "FishZeta $resolvedTag ($cleanBuildVersion)"
}

$launcherSha256 = $null
$launcherSizeBytes = $null
$launcherSizeKb = $null
$bootstrapperVersion = $null
$bootstrapperBuildVersion = $null
$bootstrapperManifest = $null
if (-not $SkipBootstrapper -and (Test-Path -LiteralPath $bootstrapperProjectPath)) {
    [xml]$bootstrapperXml = Get-Content -LiteralPath $bootstrapperProjectPath -Raw -Encoding UTF8
    $bootstrapperVersion = Get-ProjectPropertyValue $bootstrapperXml "Version"
    $rawBootstrapperBuild = Get-ProjectPropertyValue $bootstrapperXml "AppBuildVersion"
    if ($bootstrapperVersion -notmatch '^\d+\.\d+\.\d+$') {
        throw "FishZeta.Bootstrapper.csproj <Version> must follow Major.Minor.Patch format. Got: '$bootstrapperVersion'"
    }
    $parsedBootstrapperBuild = ConvertTo-AppleBuildTuple $rawBootstrapperBuild
    if ($null -eq $parsedBootstrapperBuild) {
        throw "FishZeta.Bootstrapper.csproj <AppBuildVersion> must follow Apple firmware build format (e.g. 1A005). Got: '$rawBootstrapperBuild'"
    }
    $bootstrapperBuildVersion = $parsedBootstrapperBuild.Normalized

    if (Test-Path -LiteralPath $bootstrapperBuildDir) {
        Remove-Item -Recurse -Force -LiteralPath $bootstrapperBuildDir
    }
    Write-Host "Building online bootstrapper FishZetaLauncher.exe ($bootstrapperVersion / $bootstrapperBuildVersion)..."
    $bootstrapperBuildArgs = @(
        "build", $bootstrapperProjectPath,
        "-c", "Release",
        "-p:DebugType=None",
        "-p:DebugSymbols=false",
        "-o", $bootstrapperBuildDir
    )
    if ($NoRestore) {
        $bootstrapperBuildArgs += "--no-restore"
    }
    if ($SkipAnalyzers) {
        $bootstrapperBuildArgs += "-p:RunAnalyzers=false"
    }
    if ($isCiBuild) {
        $bootstrapperBuildArgs += "-p:ContinuousIntegrationBuild=true"
    }
    & dotnet @bootstrapperBuildArgs

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build for FishZeta.Bootstrapper failed with exit code $LASTEXITCODE."
    }

    $builtLauncher = Join-Path $bootstrapperBuildDir "FishZetaLauncher.exe"
    if (-not (Test-Path -LiteralPath $builtLauncher)) {
        throw "Expected bootstrapper executable not found: $builtLauncher"
    }

    Copy-Item -LiteralPath $builtLauncher -Destination $launcherOutPath -Force
    Remove-Item -Recurse -Force -LiteralPath $bootstrapperBuildDir
    $launcherSha256 = Get-FastSha256Hex $launcherOutPath
    $launcherSizeBytes = (Get-Item -LiteralPath $launcherOutPath).Length
    $launcherSizeKb = [Math]::Round($launcherSizeBytes / 1KB, 1)

    $bootstrapperManifest = [ordered]@{
        version      = $bootstrapperVersion
        buildVersion = $bootstrapperBuildVersion
        assetName    = "FishZetaLauncher.exe"
        downloadUrl  = "$baseDownloadPrefix/FishZetaLauncher.exe"
        sha256       = $launcherSha256
        sizeBytes    = $launcherSizeBytes
    }
}

$manifest = [ordered]@{
    version                     = $cleanVersion
    buildVersion                = $cleanBuildVersion
    publishedAt                 = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    releaseNotes                = $notesText.Trim()
    releasePageUrl              = $releasePageUrl
    assetName                   = $assetName
    downloadUrl                 = $downloadUrl
    sha256                      = $sha256
    sizeBytes                   = $fileInfo.Length
    deploymentMode              = $deploymentMode
    dotnetDesktopRuntimeVersion = if ($isSelfContained) { $null } else { "10.0" }
    patches                     = @($patches)
}
if ($null -ne $bootstrapperManifest) {
    $manifest["bootstrapper"] = $bootstrapperManifest
}

$manifestJson = $manifest | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText($manifestPath, $manifestJson + "`n", $utf8NoBom)
[System.IO.File]::WriteAllText($notesOutPath, $notesText.Trim() + "`n", $utf8NoBom)

$checksumLines = [System.Collections.Generic.List[string]]::new()
$checksumLines.Add("$sha256  $assetName")
if (-not [string]::IsNullOrWhiteSpace($launcherSha256)) {
    $checksumLines.Add("$launcherSha256  FishZetaLauncher.exe")
}
foreach ($patchEntry in $patches) {
    $checksumLines.Add("$($patchEntry['sha256'])  $($patchEntry['assetName'])")
}
$checksumsOutPath = Join-Path $outputRoot "SHA256SUMS.txt"
[System.IO.File]::WriteAllText($checksumsOutPath, ($checksumLines -join "`n") + "`n", $utf8NoBom)

Remove-Item -Recurse -Force -LiteralPath $publishDir

Write-Host ""
Write-Host "Release artifacts generated:"
Write-Host "  Version       : $cleanVersion ($cleanBuildVersion) [$deploymentMode]"
Write-Host "  Full ZIP      : $zipPath ($([Math]::Round($fileInfo.Length / 1MB, 2)) MB)"
Write-Host "  Full SHA-256  : $sha256"
Write-Host "  Files Manifest: $filesManifestPath"
Write-Host "  UpdateManifest: $manifestPath (patches=$($patches.Count))"
Write-Host "  Checksums     : $checksumsOutPath"
if (-not [string]::IsNullOrWhiteSpace($launcherSha256)) {
    Write-Host "  Bootstrapper  : $launcherOutPath ($bootstrapperVersion / $bootstrapperBuildVersion, $launcherSizeKb KB)"
    Write-Host "  Launcher SHA  : $launcherSha256"
}

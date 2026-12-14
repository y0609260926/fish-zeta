param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [string]$BuildVersion = "",

    [string]$TagName = "",

    [string]$Repo = "y0609260926/fish-zeta",

    [string]$ReleaseNotes = "",

    [string]$ReleaseNotesFile = "",

    [string[]]$PreviousManifestPaths = @(),

    [switch]$FrameworkDependent,

    [switch]$SelfContained,

    [switch]$SkipBootstrapper,

    [string]$DownloadBaseUrl = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$cleanVersion = $Version.Trim().TrimStart('v', 'V')
if ($cleanVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must follow Major.Minor.Patch format (e.g. 1.0.1). Got: '$Version'"
}

$resolvedTag = if (-not [string]::IsNullOrWhiteSpace($TagName)) { $TagName.Trim() } else { "v$cleanVersion" }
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
    $csprojBuild = ($csprojXml.Project.PropertyGroup | ForEach-Object { $_.AppBuildVersion } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1)
    if (-not [string]::IsNullOrWhiteSpace($csprojBuild)) {
        $cleanBuildVersion = $csprojBuild.Trim()
    }
}

if ([string]::IsNullOrWhiteSpace($cleanBuildVersion)) {
    throw "BuildVersion is required (pass -BuildVersion or set <AppBuildVersion> in FishZeta.csproj)."
}

if ($cleanBuildVersion -match '^(\d+)([A-Za-z]+)(\d+)([A-Za-z]?)$') {
    $cleanBuildVersion = "$($Matches[1])$($Matches[2].ToUpperInvariant())$($Matches[3])$($Matches[4].ToLowerInvariant())"
} else {
    throw "BuildVersion must follow Apple firmware build format (e.g. 26A102 or 26A102a). Got: '$cleanBuildVersion'"
}

if (Test-Path $publishDir) {
    Remove-Item -Recurse -Force $publishDir
}
New-Item -ItemType Directory -Force -Path $outputRoot | Out-Null

# Clean stale patch archives from previous local runs.
Get-ChildItem -Path $outputRoot -Filter "FishZeta-patch-*.zip" -ErrorAction SilentlyContinue | Remove-Item -Force

$isSelfContained = $SelfContained.IsPresent -and -not $FrameworkDependent.IsPresent
$selfContainedFlag = if ($isSelfContained) { "true" } else { "false" }
$deploymentMode = if ($isSelfContained) { "self-contained" } else { "framework-dependent" }
Write-Host "Publishing FishZeta $cleanVersion ($cleanBuildVersion) (win-x64, mode=$deploymentMode)..."

& dotnet publish $projectPath `
    -c Release `
    -r win-x64 `
    --self-contained $selfContainedFlag `
    -p:Version=$cleanVersion `
    -p:AppBuildVersion=$cleanBuildVersion `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $publishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

if (Test-Path $zipPath) {
    Remove-Item -Force $zipPath
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
Write-Host "Creating full portable archive: $zipPath"
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $publishDir,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Fastest,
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

# Generate file-level delta patches against up to 3 previous releases.
$patches = @()
$seenFromBuilds = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)

foreach ($prevPath in ($PreviousManifestPaths | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })) {
    if ($patches.Count -ge 3) { break }
    if (-not (Test-Path $prevPath)) {
        Write-Warning "Previous files-manifest not found, skipping: $prevPath"
        continue
    }

    try {
        $prevObj = Get-Content -Path $prevPath -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        Write-Warning "Failed to parse previous files-manifest '$prevPath': $($_.Exception.Message)"
        continue
    }

    $fromBuild = if ($null -ne $prevObj.buildVersion) { [string]$prevObj.buildVersion } else { "" }
    $fromVersion = if ($null -ne $prevObj.version) { [string]$prevObj.version } else { "" }
    if ([string]::IsNullOrWhiteSpace($fromBuild) -or $fromBuild -ieq $cleanBuildVersion) {
        continue
    }
    if (-not $seenFromBuilds.Add($fromBuild)) {
        continue
    }

    $prevFilesTable = @{}
    if ($null -ne $prevObj.files) {
        foreach ($prop in $prevObj.files.PSObject.Properties) {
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
    if (Test-Path $patchZipPath) {
        Remove-Item -Force $patchZipPath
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

    $patchInfo = Get-Item $patchZipPath
    if ($patchInfo.Length -ge ($fileInfo.Length * 0.85)) {
        Write-Host "Delta patch $patchAssetName ($([Math]::Round($patchInfo.Length / 1MB, 2)) MB) is >= 85% of full archive; discarding patch."
        Remove-Item -Force $patchZipPath
        continue
    }

    $patchSha256 = (Get-FileHash -Path $patchZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "Generated delta patch: $patchAssetName ($([Math]::Round($patchInfo.Length / 1MB, 2)) MB, changed=$($changedFiles.Count), deleted=$($deletedFiles.Count))"

    $patches += [ordered]@{
        fromVersion      = $fromVersion
        fromBuildVersion = $fromBuild
        assetName        = $patchAssetName
        downloadUrl      = "$baseDownloadPrefix/$patchAssetName"
        sha256           = $patchSha256
        sizeBytes        = $patchInfo.Length
        deletedFiles     = @($deletedFiles)
    }
}

$notesText = $ReleaseNotes
if ([string]::IsNullOrWhiteSpace($notesText) -and -not [string]::IsNullOrWhiteSpace($ReleaseNotesFile) -and (Test-Path $ReleaseNotesFile)) {
    $notesText = Get-Content -Path $ReleaseNotesFile -Raw -Encoding UTF8
}
if ([string]::IsNullOrWhiteSpace($notesText)) {
    $notesText = "FishZeta $resolvedTag ($cleanBuildVersion)"
}

$launcherSha256 = $null
$launcherSizeBytes = $null
$launcherSizeKb = $null
$bootstrapperManifest = $null
if (-not $SkipBootstrapper -and (Test-Path $bootstrapperProjectPath)) {
    if (Test-Path $bootstrapperBuildDir) {
        Remove-Item -Recurse -Force $bootstrapperBuildDir
    }
    Write-Host "Building online bootstrapper (FishZetaLauncher.exe)..."
    & dotnet build $bootstrapperProjectPath `
        -c Release `
        -p:Version=$cleanVersion `
        -p:AppBuildVersion=$cleanBuildVersion `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $bootstrapperBuildDir

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build for FishZeta.Bootstrapper failed with exit code $LASTEXITCODE."
    }

    $builtLauncher = Join-Path $bootstrapperBuildDir "FishZetaLauncher.exe"
    if (-not (Test-Path $builtLauncher)) {
        throw "Expected bootstrapper executable not found: $builtLauncher"
    }

    Copy-Item -Path $builtLauncher -Destination $launcherOutPath -Force
    Remove-Item -Recurse -Force $bootstrapperBuildDir
    $launcherSha256 = Get-FastSha256Hex $launcherOutPath
    $launcherSizeBytes = (Get-Item $launcherOutPath).Length
    $launcherSizeKb = [Math]::Round($launcherSizeBytes / 1KB, 1)

    $bootstrapperManifest = [ordered]@{
        version      = $cleanVersion
        buildVersion = $cleanBuildVersion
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

Remove-Item -Recurse -Force $publishDir

Write-Host ""
Write-Host "Release artifacts generated:"
Write-Host "  Version       : $cleanVersion ($cleanBuildVersion) [$deploymentMode]"
Write-Host "  Full ZIP      : $zipPath ($([Math]::Round($fileInfo.Length / 1MB, 2)) MB)"
Write-Host "  Full SHA-256  : $sha256"
Write-Host "  Files Manifest: $filesManifestPath"
Write-Host "  UpdateManifest: $manifestPath (patches=$($patches.Count))"
if (-not [string]::IsNullOrWhiteSpace($launcherSha256)) {
    Write-Host "  Bootstrapper  : $launcherOutPath ($launcherSizeKb KB)"
    Write-Host "  Launcher SHA  : $launcherSha256"
}

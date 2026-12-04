param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [string]$BuildVersion = "",

    [string]$Repo = "y0609260926/fish-zeta",

    [string]$ReleaseNotes = "",

    [string]$ReleaseNotesFile = "",

    [switch]$FrameworkDependent,

    [string]$DownloadBaseUrl = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$cleanVersion = $Version.Trim().TrimStart('v', 'V')
if ($cleanVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must follow Major.Minor.Patch format (e.g. 1.0.1). Got: '$Version'"
}

$tagName = "v$cleanVersion"
$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "src\FishZeta\FishZeta.csproj"
$outputRoot = Join-Path $repoRoot "artifacts\release"
$publishDir = Join-Path $outputRoot "publish-$cleanVersion"
$assetName = "FishZeta-$tagName-win-x64.zip"
$zipPath = Join-Path $outputRoot $assetName
$manifestPath = Join-Path $outputRoot "update-manifest.json"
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

$selfContained = if ($FrameworkDependent) { "false" } else { "true" }
Write-Host "Publishing FishZeta $cleanVersion ($cleanBuildVersion) (win-x64, self-contained=$selfContained)..."

& dotnet publish $projectPath `
    -c Release `
    -r win-x64 `
    --self-contained $selfContained `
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

Write-Host "Creating portable archive: $zipPath"
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $publishDir,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)

$fileInfo = Get-Item $zipPath
$sha256 = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()

$notesText = $ReleaseNotes
if ([string]::IsNullOrWhiteSpace($notesText) -and -not [string]::IsNullOrWhiteSpace($ReleaseNotesFile) -and (Test-Path $ReleaseNotesFile)) {
    $notesText = Get-Content -Path $ReleaseNotesFile -Raw -Encoding UTF8
}
if ([string]::IsNullOrWhiteSpace($notesText)) {
    $notesText = "FishZeta $tagName"
}

$releasePageUrl = "https://github.com/$Repo/releases/tag/$tagName"
if (-not [string]::IsNullOrWhiteSpace($DownloadBaseUrl)) {
    $downloadUrl = "$($DownloadBaseUrl.TrimEnd('/'))/$assetName"
} else {
    $downloadUrl = "https://github.com/$Repo/releases/download/$tagName/$assetName"
}

$manifest = [ordered]@{
    version        = $cleanVersion
    buildVersion   = $cleanBuildVersion
    publishedAt    = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    releaseNotes   = $notesText.Trim()
    releasePageUrl = $releasePageUrl
    assetName      = $assetName
    downloadUrl    = $downloadUrl
    sha256         = $sha256
    sizeBytes      = $fileInfo.Length
}

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$manifestJson = $manifest | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($manifestPath, $manifestJson + "`n", $utf8NoBom)
[System.IO.File]::WriteAllText($notesOutPath, $notesText.Trim() + "`n", $utf8NoBom)

Remove-Item -Recurse -Force $publishDir

Write-Host ""
Write-Host "Release artifacts generated:"
Write-Host "  Version : $cleanVersion ($cleanBuildVersion)"
Write-Host "  ZIP     : $zipPath ($([Math]::Round($fileInfo.Length / 1MB, 2)) MB)"
Write-Host "  SHA-256 : $sha256"
Write-Host "  Manifest: $manifestPath"
Write-Host ""
Write-Host "Publish manually with GitHub CLI:"
Write-Host "  gh release create $tagName `"$zipPath`" `"$manifestPath`" --repo $Repo --title `"FishZeta $tagName ($cleanBuildVersion)`" --notes-file `"$notesOutPath`""

param(
    [switch]$GitHubOutput
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot

function Get-FileSha256Hex([string]$Path) {
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        return [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant()
    } finally {
        $stream.Dispose()
    }
}

function Get-StringSha256Prefix([string]$Text, [int]$Length = 16) {
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($Text)
    return [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant().Substring(0, $Length)
}

# Deterministic NuGet cache key from all .csproj files and optional props files.
$depEntries = [System.Collections.Generic.List[string]]::new()
$csprojSearchRoots = @((Join-Path $repoRoot "src"), (Join-Path $repoRoot "tests")) | Where-Object { Test-Path -LiteralPath $_ }
$csprojFiles = @(Get-ChildItem -Path $csprojSearchRoots -Filter "*.csproj" -Recurse -File | Sort-Object FullName)
foreach ($projFile in $csprojFiles) {
    [xml]$projXml = Get-Content -LiteralPath $projFile.FullName -Raw -Encoding UTF8
    $relProj = [System.IO.Path]::GetRelativePath($repoRoot, $projFile.FullName).Replace('\', '/')
    foreach ($pg in $projXml.Project.PropertyGroup) {
        foreach ($propName in @("TargetFramework", "TargetFrameworks", "RuntimeIdentifier", "RuntimeIdentifiers")) {
            $tfProp = $pg.PSObject.Properties[$propName]
            if ($null -ne $tfProp -and -not [string]::IsNullOrWhiteSpace([string]$tfProp.Value)) {
                $depEntries.Add("${relProj}:${propName}=$([string]$tfProp.Value)")
            }
        }
    }
    foreach ($ig in $projXml.Project.ItemGroup) {
        $prProp = $ig.PSObject.Properties["PackageReference"]
        if ($null -eq $prProp -or $null -eq $prProp.Value) { continue }
        foreach ($pr in @($prProp.Value)) {
            $incProp = $pr.PSObject.Properties["Include"]
            $inc = if ($null -ne $incProp) { [string]$incProp.Value } else { "" }
            $verProp = $pr.PSObject.Properties["Version"]
            $prVer = if ($null -ne $verProp) { [string]$verProp.Value } else { "" }
            $voProp = $pr.PSObject.Properties["VersionOverride"]
            $prVo = if ($null -ne $voProp) { [string]$voProp.Value } else { "" }
            $depEntries.Add("${relProj}:PackageReference=${inc}@${prVer}|override=${prVo}")
        }
    }
}
foreach ($propsFile in @("Directory.Build.props", "Directory.Packages.props")) {
    $propsPath = Join-Path $repoRoot $propsFile
    if (Test-Path -LiteralPath $propsPath) {
        $propsHash = Get-FileSha256Hex $propsPath
        $depEntries.Add("${propsFile}:sha256=${propsHash}")
    }
}
$depEntries.Sort([System.StringComparer]::Ordinal)
$nugetKey = Get-StringSha256Prefix ($depEntries -join "`n") 16

# Deterministic native Concertante DLL cache key from source, project, and build script files.
$concertanteEntries = [System.Collections.Generic.List[string]]::new()
$concertanteDir = Join-Path $repoRoot "src\FishZeta.Concertante"
$concertanteExtensions = [System.Collections.Generic.HashSet[string]]::new(
    [string[]]@(".h", ".hpp", ".c", ".cpp", ".vcxproj", ".def", ".rc"),
    [System.StringComparer]::OrdinalIgnoreCase
)
$concertanteFiles = [System.Collections.Generic.List[System.IO.FileInfo]]::new()
if (Test-Path -LiteralPath $concertanteDir) {
    foreach ($f in (Get-ChildItem -LiteralPath $concertanteDir -Recurse -File)) {
        if ($f.FullName -match '[\\/](bin|obj)[\\/]') { continue }
        if (-not $concertanteExtensions.Contains($f.Extension)) { continue }
        $concertanteFiles.Add($f)
    }
}
$buildConcertanteScript = Join-Path $repoRoot "scripts\Build-Concertante.ps1"
if (Test-Path -LiteralPath $buildConcertanteScript) {
    $concertanteFiles.Add((Get-Item -LiteralPath $buildConcertanteScript))
}
foreach ($f in $concertanteFiles) {
    $relPath = [System.IO.Path]::GetRelativePath($repoRoot, $f.FullName).Replace('\', '/')
    $fileHash = Get-FileSha256Hex $f.FullName
    $concertanteEntries.Add("${relPath}:sha256=${fileHash}")
}
$concertanteEntries.Sort([System.StringComparer]::Ordinal)
$concertanteKey = Get-StringSha256Prefix ($concertanteEntries -join "`n") 16

# Deterministic native Fish.Precursor.Engine DLL cache key from source, project, and build script files.
$precursorEngineEntries = [System.Collections.Generic.List[string]]::new()
$precursorEngineDir = Join-Path $repoRoot "src\Fish.Precursor.Engine"
$precursorEngineFiles = [System.Collections.Generic.List[System.IO.FileInfo]]::new()
if (Test-Path -LiteralPath $precursorEngineDir) {
    foreach ($f in (Get-ChildItem -LiteralPath $precursorEngineDir -Recurse -File)) {
        if ($f.FullName -match '[\\/](bin|obj)[\\/]') { continue }
        if (-not $concertanteExtensions.Contains($f.Extension)) { continue }
        $precursorEngineFiles.Add($f)
    }
}
$buildPrecursorEngineScript = Join-Path $repoRoot "scripts\Build-PrecursorEngine.ps1"
if (Test-Path -LiteralPath $buildPrecursorEngineScript) {
    $precursorEngineFiles.Add((Get-Item -LiteralPath $buildPrecursorEngineScript))
}
foreach ($f in $precursorEngineFiles) {
    $relPath = [System.IO.Path]::GetRelativePath($repoRoot, $f.FullName).Replace('\', '/')
    $fileHash = Get-FileSha256Hex $f.FullName
    $precursorEngineEntries.Add("${relPath}:sha256=${fileHash}")
}
$precursorEngineEntries.Sort([System.StringComparer]::Ordinal)
$precursorEngineKey = Get-StringSha256Prefix ($precursorEngineEntries -join "`n") 16

if ($GitHubOutput -and -not [string]::IsNullOrWhiteSpace($env:GITHUB_OUTPUT)) {
    "nuget_key=$nugetKey" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
    "concertante_key=$concertanteKey" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
    "precursor_engine_key=$precursorEngineKey" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
}

[pscustomobject]@{
    NuGetKey           = $nugetKey
    ConcertanteKey     = $concertanteKey
    PrecursorEngineKey = $precursorEngineKey
}

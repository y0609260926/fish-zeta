param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$vcxproj = Join-Path $repoRoot "src\FishZeta.Concertante\FishZeta.Concertante.vcxproj"
$builtDll = Join-Path $repoRoot "src\FishZeta.Concertante\bin\$Configuration\x64\FishZeta.Concertante.dll"
$targetDir = Join-Path $repoRoot "src\FishZeta\bin\$Configuration\net10.0-windows10.0.19041.0"

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) {
    Write-Warning "vswhere.exe not found. Please install Visual Studio with 'Desktop development with C++' (MSVC x64 + Windows SDK)."
    exit 1
}

$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ([string]::IsNullOrWhiteSpace($vsPath)) {
    Write-Warning "No Visual Studio installation with MSVC C++ x64 build tools was found."
    Write-Host "Install '使用 C++ 的桌面开发' (Desktop development with C++) and Windows 10/11 SDK in Visual Studio Installer, then re-run:"
    Write-Host "  .\scripts\Build-Concertante.ps1 -Configuration $Configuration"
    exit 1
}

$msbuild = Join-Path $vsPath "MSBuild\Current\Bin\amd64\MSBuild.exe"
if (-not (Test-Path $msbuild)) {
    $msbuild = Join-Path $vsPath "MSBuild\Current\Bin\MSBuild.exe"
}
if (-not (Test-Path $msbuild)) {
    Write-Warning "MSBuild.exe not found under '$vsPath'."
    exit 1
}

$toolset = Get-ChildItem -Path (Join-Path $vsPath "MSBuild\Microsoft\VC") -Directory -ErrorAction SilentlyContinue |
    ForEach-Object {
        Get-ChildItem -Path (Join-Path $_.FullName "Platforms\x64\PlatformToolsets") -Directory -ErrorAction SilentlyContinue
    } |
    Where-Object { $_.Name -match '^v14\d+$' } |
    Sort-Object { [int]($_.Name.Substring(1)) } -Descending |
    Select-Object -First 1 -ExpandProperty Name

$msbuildArgs = @($vcxproj, "/p:Configuration=$Configuration", "/p:Platform=x64", "/m", "/v:minimal")
if (-not [string]::IsNullOrWhiteSpace($toolset)) {
    Write-Host "Using MSVC PlatformToolset: $toolset"
    $msbuildArgs += "/p:PlatformToolset=$toolset"
}

& $msbuild @msbuildArgs
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

if (-not (Test-Path $builtDll)) {
    Write-Error "Build succeeded but expected output DLL was not found: $builtDll"
    exit 1
}

if (Test-Path $targetDir) {
    Copy-Item -Path $builtDll -Destination (Join-Path $targetDir "FishZeta.Concertante.dll") -Force
    Write-Host "Copied FishZeta.Concertante.dll to $targetDir"
}
Write-Host "Successfully built $builtDll"

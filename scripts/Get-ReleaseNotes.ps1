param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [string]$BuildVersion = "",

    [string]$TagName = "",

    [string]$PrevTag = "",

    [string]$NotesFilePath = "",

    [string]$OutFile = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$cleanVersion = $Version.Trim().TrimStart('v', 'V')
if ($cleanVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must follow Major.Minor.Patch format. Got: '$Version'"
}

$cleanBuild = $BuildVersion.Trim()
if (-not [string]::IsNullOrWhiteSpace($cleanBuild)) {
    if ($cleanBuild -notmatch '^(\d+)([A-Za-z]+)(\d+)([A-Za-z]?)$') {
        throw "BuildVersion must follow Apple firmware build format (e.g. 26A191). Got: '$BuildVersion'"
    }
    $cleanBuild = "$($Matches[1])$($Matches[2].ToUpperInvariant())$($Matches[3])$($Matches[4].ToLowerInvariant())"
}

$resolvedTag = if (-not [string]::IsNullOrWhiteSpace($TagName)) { $TagName.Trim() } else { "v$cleanVersion" }
$resolvedNotesPath = if (-not [string]::IsNullOrWhiteSpace($NotesFilePath)) {
    $NotesFilePath
} else {
    Join-Path $repoRoot "RELEASE_NOTES.md"
}

function Strip-HtmlComments([string]$Text) {
    if ([string]::IsNullOrEmpty($Text)) { return "" }
    return [regex]::Replace($Text, '<!--[\s\S]*?-->', '')
}

function Resolve-PrevTag([string]$ExplicitPrevTag, [string]$CurrentTag) {
    if (-not [string]::IsNullOrWhiteSpace($ExplicitPrevTag)) {
        return $ExplicitPrevTag.Trim()
    }

    $prevNativePref = $PSNativeCommandUseErrorActionPreference
    $PSNativeCommandUseErrorActionPreference = $false
    try {
        Push-Location $repoRoot
        try {
            $tagExists = $false
            git rev-parse --verify --quiet "refs/tags/$CurrentTag^{commit}" *> $null
            if ($LASTEXITCODE -eq 0) {
                $tagExists = $true
            }

            if ($tagExists) {
                git rev-parse --verify --quiet "$CurrentTag^" *> $null
                if ($LASTEXITCODE -eq 0) {
                    $descOut = (git describe --tags --abbrev=0 --match "v*.*.*" "$CurrentTag^" 2>$null)
                    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($descOut)) {
                        return $descOut.Trim()
                    }
                }
            } else {
                $descOut = (git describe --tags --abbrev=0 --match "v*.*.*" --exclude "$CurrentTag" HEAD 2>$null)
                if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($descOut)) {
                    return $descOut.Trim()
                }
            }
            return ""
        } finally {
            $global:LASTEXITCODE = 0
            Pop-Location
        }
    } finally {
        $PSNativeCommandUseErrorActionPreference = $prevNativePref
    }
}

function Test-NotesFileChangedSincePrevTag([string]$Path, [string]$PreviousTag) {
    if ([string]::IsNullOrWhiteSpace($PreviousTag)) {
        return $true
    }

    $prevNativePref = $PSNativeCommandUseErrorActionPreference
    $PSNativeCommandUseErrorActionPreference = $false
    try {
        Push-Location $repoRoot
        try {
            $relPath = [System.IO.Path]::GetRelativePath($repoRoot, (Resolve-Path -LiteralPath $Path).Path).Replace('\', '/')
            $diffOut = (git diff --name-only "$PreviousTag..HEAD" -- $relPath 2>$null | Out-String).Trim()
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($diffOut)) {
                return $true
            }
            $wtOut = (git status --porcelain -- $relPath 2>$null | Out-String).Trim()
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($wtOut)) {
                return $true
            }
            return $false
        } finally {
            $global:LASTEXITCODE = 0
            Pop-Location
        }
    } finally {
        $PSNativeCommandUseErrorActionPreference = $prevNativePref
    }
}

function Try-ExtractFromReleaseNotesFile(
    [string]$Path,
    [string]$Ver,
    [string]$Build,
    [string]$Tag,
    [string]$PreviousTag)
{
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return $null
    }

    $raw = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $Path).Path, [System.Text.Encoding]::UTF8)
    $cleaned = (Strip-HtmlComments $raw) -replace "`r`n", "`n" -replace "`r", "`n"
    if ([string]::IsNullOrWhiteSpace($cleaned)) {
        return $null
    }

    $lines = $cleaned.Split("`n")
    $sections = [System.Collections.Generic.List[object]]::new()
    $currentHeading = $null
    $currentBody = [System.Collections.Generic.List[string]]::new()

    foreach ($line in $lines) {
        if ($line -match '^##\s+(.+?)\s*$') {
            if ($null -ne $currentHeading) {
                $sections.Add([pscustomobject]@{
                    Heading = $currentHeading
                    Body    = ($currentBody -join "`n").Trim()
                })
            }
            $currentHeading = $Matches[1].Trim()
            $currentBody = [System.Collections.Generic.List[string]]::new()
        } elseif ($null -ne $currentHeading) {
            $currentBody.Add($line)
        }
    }
    if ($null -ne $currentHeading) {
        $sections.Add([pscustomobject]@{
            Heading = $currentHeading
            Body    = ($currentBody -join "`n").Trim()
        })
    }

    # Case 1: Multi-version sections using "## vX.Y.Z (BUILD)" / "## vX.Y.Z-BUILD" / "## vX.Y.Z"
    if ($sections.Count -gt 0) {
        $verEsc = [regex]::Escape($Ver)
        $tagEsc = [regex]::Escape($Tag)
        $buildEsc = if (-not [string]::IsNullOrWhiteSpace($Build)) { [regex]::Escape($Build) } else { "" }

        # 1a. Exact build match (e.g. "## v1.4.2 (26A191)" or "## v1.4.2-26A191" or "## 1.4.2 (26A191)")
        if (-not [string]::IsNullOrWhiteSpace($Build)) {
            foreach ($sec in $sections) {
                if ([string]::IsNullOrWhiteSpace($sec.Body)) { continue }
                $h = $sec.Heading
                if ($h -match "(?i)^(?:$tagEsc|v?$verEsc\s*[-(\[]\s*$buildEsc\s*[)\]]?)(?:\s|$)") {
                    return $sec.Body
                }
            }
        }

        # 1b. Exact version heading without a conflicting build identifier (e.g. "## v1.4.2" or "## 1.4.2")
        $fileChanged = Test-NotesFileChangedSincePrevTag $Path $PreviousTag
        foreach ($sec in $sections) {
            if ([string]::IsNullOrWhiteSpace($sec.Body)) { continue }
            $h = $sec.Heading
            if ($h -match "(?i)^v?$verEsc(?:\s*-\s*\d{4}-\d{2}-\d{2})?$") {
                if ($Tag -ieq "v$Ver" -or $fileChanged) {
                    return $sec.Body
                }
            }
        }

        return $null
    }

    # Case 2: Heading-less RELEASE_NOTES.md (only used if modified since previous release tag)
    if (-not (Test-NotesFileChangedSincePrevTag $Path $PreviousTag)) {
        return $null
    }

    $bodyLines = @($lines | Where-Object { $_ -notmatch '^#\s+' })
    $plainBody = ($bodyLines -join "`n").Trim()
    if (-not [string]::IsNullOrWhiteSpace($plainBody)) {
        return $plainBody
    }

    return $null
}

function Clean-CommitSubject([string]$Subject) {
    if ([string]::IsNullOrWhiteSpace($Subject)) {
        return $null
    }

    $s = $Subject.Trim()
    if ($s -match '^Merge\s+') {
        return $null
    }

    # Extract user-readable trailing summary from automated release commits, dropping boilerplate prefixes.
    if ($s -match '(?i)^chore\(release\):\s*v?\d+\.\d+\.\d+(?:-[A-Za-z0-9._-]+)?(?:\s*\([^)]+\))?(?:\s*&\s*Bootstrapper\s+v?\d+\.\d+\.\d+(?:\s*\([^)]+\))?)?\s*(.*)$') {
        $tail = $Matches[1].Trim(" ", "-", ":", ";")
        if ([string]::IsNullOrWhiteSpace($tail) -or $tail -match '(?i)^(release update|release|bump version|version bump)$') {
            return $null
        }
        return $tail
    }

    # Filter out internal/maintenance commits.
    if ($s -match '(?i)^(chore|ci|build|test|docs|style)(\([^)]*\))?!?:\s*') {
        return $null
    }

    # Strip Conventional Commits prefix from user-facing commits.
    $s = [regex]::Replace($s, '(?i)^(feat|fix|perf|refactor|ui|ux|revert)(\([^)]*\))?!?:\s*', '')
    $s = $s.Trim()
    if ([string]::IsNullOrWhiteSpace($s)) {
        return $null
    }

    return $s
}

function Get-CleanedGitLogNotes([string]$PreviousTag) {
    $prevNativePref = $PSNativeCommandUseErrorActionPreference
    $PSNativeCommandUseErrorActionPreference = $false
    try {
        Push-Location $repoRoot
        try {
            $rawSubjects = if (-not [string]::IsNullOrWhiteSpace($PreviousTag)) {
                git log "$PreviousTag..HEAD" --pretty=format:"%s"
            } else {
                git log -n 20 --pretty=format:"%s"
            }
            if ($LASTEXITCODE -ne 0 -or $null -eq $rawSubjects) {
                return ""
            }

            $items = [System.Collections.Generic.List[string]]::new()
            $seen = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
            foreach ($line in @($rawSubjects)) {
                $cleaned = Clean-CommitSubject ([string]$line)
                if (-not [string]::IsNullOrWhiteSpace($cleaned) -and $seen.Add($cleaned)) {
                    $items.Add("- $cleaned")
                }
            }

            return ($items -join "`n").Trim()
        } finally {
            $global:LASTEXITCODE = 0
            Pop-Location
        }
    } finally {
        $PSNativeCommandUseErrorActionPreference = $prevNativePref
    }
}

$resolvedPrevTag = Resolve-PrevTag $PrevTag $resolvedTag
$source = "default"
$notes = Try-ExtractFromReleaseNotesFile $resolvedNotesPath $cleanVersion $cleanBuild $resolvedTag $resolvedPrevTag

if (-not [string]::IsNullOrWhiteSpace($notes)) {
    $source = "RELEASE_NOTES.md"
} else {
    $gitNotes = Get-CleanedGitLogNotes $resolvedPrevTag
    if (-not [string]::IsNullOrWhiteSpace($gitNotes)) {
        $notes = $gitNotes
        $source = "git-log-cleaned"
    } else {
        $notes = if (-not [string]::IsNullOrWhiteSpace($cleanBuild)) {
            "FishZeta $resolvedTag ($cleanBuild)"
        } else {
            "FishZeta $resolvedTag"
        }
        $source = "default"
    }
}

if (-not [string]::IsNullOrWhiteSpace($OutFile)) {
    $outDir = Split-Path -Parent $OutFile
    if (-not [string]::IsNullOrWhiteSpace($outDir)) {
        New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    }
    [System.IO.File]::WriteAllText($OutFile, $notes.Trim() + "`n", [System.Text.UTF8Encoding]::new($false))
}

[pscustomobject]@{
    Notes   = $notes.Trim()
    Source  = $source
    PrevTag = $resolvedPrevTag
}

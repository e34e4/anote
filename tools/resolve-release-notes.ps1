# Builds the GitHub release body for one aNote version.
# Usage: pwsh tools/resolve-release-notes.ps1 -IntegerVersion 249 -DisplayVersion 1.3.143 [-OutputPath release-notes.txt]
#
# Precedence:
#   1. fastlane/metadata/android/en-US/changelogs/{IntegerVersion}.txt
#   2. The matching "## Version {DisplayVersion}" section in releasenotes.md
#   3. Git commit subjects since the previous v1.* tag that is an ancestor of HEAD
#   4. A one-line version note, if git history is unavailable
#
# The publish job in .github/workflows/build-anote.yml must checkout with fetch-depth: 0
# so the git fallback can see tags.

param(
    [Parameter(Mandatory = $true)][string]$IntegerVersion,
    [Parameter(Mandatory = $true)][string]$DisplayVersion,
    [string]$OutputPath = "release-notes.txt",
    [string]$RepoRoot = ""
)

$ErrorActionPreference = "Stop"
if (Test-Path variable:PSNativeCommandUseErrorActionPreference) {
    $PSNativeCommandUseErrorActionPreference = $false
}

$IntegerVersion = $IntegerVersion.Trim()
$DisplayVersion = $DisplayVersion.Trim()
if ($IntegerVersion -notmatch '^\d+$') {
    throw "IntegerVersion must be a positive integer (ApplicationVersion). Got '$IntegerVersion'."
}
if ($DisplayVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "DisplayVersion must look like 1.3.143 (ApplicationDisplayVersion). Got '$DisplayVersion'."
}

$Root = if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    Split-Path -Parent $PSScriptRoot
} else {
    (Resolve-Path -LiteralPath $RepoRoot).Path
}
Set-Location -LiteralPath $Root

$OutputFullPath = if ([System.IO.Path]::IsPathRooted($OutputPath)) {
    $OutputPath
} else {
    Join-Path $Root $OutputPath
}

$ChangelogPath = Join-Path $Root "fastlane/metadata/android/en-US/changelogs/$IntegerVersion.txt"
$ReleaseNotesPath = Join-Path $Root "releasenotes.md"
$MaxGitSubjects = 30

function Read-TextFile([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) {
        return $null
    }
    return [System.IO.File]::ReadAllText($Path)
}

function Convert-ToReleaseBody([string]$Text) {
    if ([string]::IsNullOrWhiteSpace($Text)) {
        return $null
    }
    $normalized = $Text.Trim() -replace "`r`n", "`n" -replace "`r", "`n"
    if ([string]::IsNullOrWhiteSpace($normalized)) {
        return $null
    }
    return $normalized
}

function Write-ReleaseBody([string]$Text, [string]$Source) {
    $body = Convert-ToReleaseBody $Text
    if ($null -eq $body) {
        return $false
    }

    $directory = Split-Path -Parent $OutputFullPath
    if (-not [string]::IsNullOrWhiteSpace($directory) -and -not (Test-Path -LiteralPath $directory)) {
        New-Item -ItemType Directory -Force -Path $directory | Out-Null
    }

    $encoding = New-Object System.Text.UTF8Encoding $false
    [System.IO.File]::WriteAllText($OutputFullPath, $body + "`n", $encoding)
    Write-Host "release-notes-source=$Source"
    Write-Host "release-notes-path=$OutputFullPath"
    Write-Host "release-notes-chars=$($body.Length)"
    if ($Source -eq "fastlane" -and $body.Length -gt 500) {
        Write-Warning "Fastlane changelog is $($body.Length) characters. Google Play allows 500."
    }
    if ($Source -ne "fastlane") {
        $why = if (Test-Path -LiteralPath $ChangelogPath) { "empty" } else { "missing" }
        Write-Warning "Fastlane changelog '$ChangelogPath' is $why. GitHub release body uses $Source. Add a non-empty changelog file to replace the fallback."
    }
    return $true
}

function Get-ReleaseNotesSection([string]$Markdown, [string]$Version) {
    if ([string]::IsNullOrWhiteSpace($Markdown)) {
        return $null
    }

    $escaped = [regex]::Escape($Version)
    $pattern = "(?m)^## Version $escaped\b[^\r\n]*\r?\n(.*?)(?=^## Version |\z)"
    $options = [System.Text.RegularExpressions.RegexOptions]::Multiline -bor `
        [System.Text.RegularExpressions.RegexOptions]::Singleline
    $match = [regex]::Match($Markdown, $pattern, $options)
    if (-not $match.Success) {
        return $null
    }

    $section = [regex]::Replace($match.Groups[1].Value, '(?m)^---\s*$', '')
    return Convert-ToReleaseBody $section
}

function Get-PreviousVersionTag([string]$CurrentTag) {
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
        Write-Warning "git is not on PATH, so commit history cannot be used as a changelog."
        return $null
    }

    $tags = @(& git tag --list "v1.*" --sort=-v:refname)
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "git tag failed (exit $LASTEXITCODE)."
        return $null
    }

    foreach ($tag in $tags) {
        $name = "$tag".Trim()
        if ([string]::IsNullOrWhiteSpace($name) -or $name -eq $CurrentTag) {
            continue
        }
        & git merge-base --is-ancestor $name HEAD | Out-Null
        if ($LASTEXITCODE -eq 0) {
            return $name
        }
    }
    return $null
}

function Get-GitCommitFallback([string]$Version, [string]$Integer) {
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
        return $null
    }

    $currentTag = "v$Version"
    $previousTag = Get-PreviousVersionTag $currentTag
    if ($previousTag) {
        $logLines = @(& git log "$previousTag..HEAD" --pretty=format:%s --no-merges)
        $header = "Auto-generated from commits since $previousTag because fastlane/metadata/android/en-US/changelogs/$Integer.txt is missing or empty."
    } else {
        $logLines = @(& git log -20 --pretty=format:%s --no-merges)
        $header = "Auto-generated from recent commits because fastlane/metadata/android/en-US/changelogs/$Integer.txt is missing or empty."
    }
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "git log failed (exit $LASTEXITCODE)."
        return $null
    }

    $subjects = New-Object System.Collections.Generic.List[string]
    foreach ($line in $logLines) {
        $subject = "$line".Trim()
        if (-not [string]::IsNullOrWhiteSpace($subject)) {
            $subjects.Add($subject)
        }
    }
    if ($subjects.Count -eq 0) {
        return $null
    }

    $shown = $subjects | Select-Object -First $MaxGitSubjects
    $bullets = @($shown | ForEach-Object { "• $_" })
    $text = $header + "`n`n" + ($bullets -join "`n")
    $extra = $subjects.Count - @($shown).Count
    if ($extra -gt 0) {
        $text += "`n• … and $extra more commits"
    }
    return $text
}

$fastlane = Convert-ToReleaseBody (Read-TextFile $ChangelogPath)
if ((Write-ReleaseBody $fastlane "fastlane")) {
    exit 0
}

$fromNotes = Get-ReleaseNotesSection (Read-TextFile $ReleaseNotesPath) $DisplayVersion
if ((Write-ReleaseBody $fromNotes "releasenotes")) {
    exit 0
}

$fromGit = Get-GitCommitFallback $DisplayVersion $IntegerVersion
if ((Write-ReleaseBody $fromGit "git")) {
    exit 0
}

$fallback = "Version $DisplayVersion`n`nNo changelog file, releasenotes.md section, or git history was available for this version."
if (-not (Write-ReleaseBody $fallback "fallback")) {
    throw "Could not write release notes to '$OutputFullPath'."
}
exit 0

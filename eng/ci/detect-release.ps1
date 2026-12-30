#requires -Version 7.0
<#
.SYNOPSIS
Decides whether build/Version.props is a releasable Starry version relative to vX.Y.Z tags.

.DESCRIPTION
Rules for the standalone Starry repository (release tags are <TagPrefix>X.Y.Z, default vX.Y.Z):
  - Only stable X.Y.Z versions can release; prerelease or malformed versions are skipped.
  - A tag that already exists is a duplicate and is skipped unless -FromTagPush is set.
  - A version not ahead of the newest other stable tag is a regression and is skipped.
  - Patch versions (Z != 0) are daily increments and never release. In particular, when no
    v0.3.0 tag exists yet, a later 0.3.1 is still a patch and is not treated as a minor release.
  - X.0.0 (X > 0) is a major release: run_linux=true, requires Linux and Windows checks/builds.
  - X.Y.0 (Y > 0) is a minor release: run_linux=false, Windows release only.
  - -ForceKind major may promote a minor X.Y.0 candidate to major (extra Linux checks);
    -ForceKind minor cannot demote a major X.0.0 version. Patch, duplicate, regression and
    prerelease stay refused in every mode.

Only an explicit vX.Y.Z tag push, a manual dispatch or the release CLI makes a release a
candidate. This script only reads Version.props and tags (git tag --list unless -ExistingTags
is supplied); it never modifies files, tags or git state.

.PARAMETER RepoRoot
Repository root. Defaults to two levels above this script (eng/ci -> root).

.PARAMETER VersionFile
Version props path, relative to RepoRoot unless rooted. Default build/Version.props.

.PARAMETER ExistingTags
Tag names to evaluate instead of running git tag --list.

.PARAMETER TagPrefix
Release tag prefix. Default v (tags vX.Y.Z).

.PARAMETER ForceKind
auto (default), minor or major.

.PARAMETER FromTagPush
The candidate tag is the tag being pushed, so it is not treated as a duplicate or previous tag.

.PARAMETER GithubOutput
Optional file path (for example $env:GITHUB_OUTPUT) receiving key=value lines.

.OUTPUTS
PSCustomObject with should_release, release_kind, version, tag, previous_tag, run_linux, reason.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$VersionFile = 'build/Version.props',
    [string[]]$ExistingTags,
    [string]$TagPrefix = 'v',
    [ValidateSet('auto', 'minor', 'major')][string]$ForceKind = 'auto',
    [switch]$FromTagPush,
    [string]$GithubOutput = ''
)
$ErrorActionPreference = 'Stop'

# Tag prefix includes the separator: 'v' -> v0.4.0, 'starry/v' -> starry/v0.4.0.
$tagPrefix = if ([string]::IsNullOrWhiteSpace($TagPrefix)) { 'v' } else { $TagPrefix.Trim().TrimEnd('/') }
$tagRegex = '^' + [regex]::Escape($tagPrefix) + '(\d+)\.(\d+)\.(\d+)$'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
} else {
    $RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path
}

$versionPath = if ([IO.Path]::IsPathRooted($VersionFile)) { $VersionFile } else { Join-Path $RepoRoot $VersionFile }
if (-not (Test-Path -LiteralPath $versionPath -PathType Leaf)) {
    throw "Version file not found: $versionPath"
}

[xml]$propsXml = Get-Content -Raw -LiteralPath $versionPath
$versionNode = $propsXml.SelectSingleNode('/Project/PropertyGroup/Version')
if ($null -eq $versionNode -or [string]::IsNullOrWhiteSpace($versionNode.InnerText)) {
    throw "No <Version> element found in $versionPath"
}
$version = $versionNode.InnerText.Trim()
$tag = "$tagPrefix$version"

function Write-Decision {
    param(
        [bool]$ShouldRelease,
        [string]$ReleaseKind,
        [string]$VersionText,
        [string]$Tag,
        [string]$PreviousTag,
        [bool]$RunLinux,
        [string]$Reason
    )
    $result = [pscustomobject]@{
        should_release = $ShouldRelease
        release_kind   = $ReleaseKind
        version        = $VersionText
        tag            = $Tag
        previous_tag   = $PreviousTag
        run_linux      = $RunLinux
        reason         = $Reason
    }
    if (-not [string]::IsNullOrWhiteSpace($GithubOutput)) {
        $lines = @(
            "should_release=$($ShouldRelease.ToString().ToLowerInvariant())"
            "release_kind=$ReleaseKind"
            "version=$VersionText"
            "tag=$Tag"
            "previous_tag=$PreviousTag"
            "run_linux=$($RunLinux.ToString().ToLowerInvariant())"
            "reason=$Reason"
        )
        Add-Content -LiteralPath $GithubOutput -Value $lines -Encoding utf8
    }
    return $result
}

if ($PSBoundParameters.ContainsKey('ExistingTags')) {
    $tags = @($ExistingTags | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_.Trim() })
} else {
    $rawTags = & git -C $RepoRoot tag --list "$tagPrefix*"
    if ($LASTEXITCODE -ne 0) { throw "git tag --list failed (exit $LASTEXITCODE)." }
    $tags = @($rawTags | ForEach-Object { $_.Trim() } | Where-Object { $_ })
}

$stableTags = @()
foreach ($t in $tags) {
    $m = [regex]::Match($t, $tagRegex)
    if ($m.Success) {
        $stableTags += [pscustomobject]@{
            Tag   = $t
            Major = [int]$m.Groups[1].Value
            Minor = [int]$m.Groups[2].Value
            Patch = [int]$m.Groups[3].Value
        }
    }
}

# Newest stable tag other than the candidate tag itself: a pushed tag is not its own predecessor.
$previous = $stableTags |
    Where-Object { $_.Tag -cne $tag } |
    Sort-Object Major, Minor, Patch -Descending |
    Select-Object -First 1
$previousTag = if ($previous) { $previous.Tag } else { '' }
$previousText = if ($previousTag) { $previousTag } else { '(no previous stable tag)' }

$parsed = [regex]::Match($version, '^(\d+)\.(\d+)\.(\d+)$')
if (-not $parsed.Success) {
    Write-Decision -ShouldRelease $false -ReleaseKind 'none' -VersionText $version -Tag $tag -PreviousTag $previousTag `
        -RunLinux $false -Reason "Version '$version' is not a stable X.Y.Z SemVer (prerelease or malformed); release skipped."
    return
}
$currMajor = [int]$parsed.Groups[1].Value
$currMinor = [int]$parsed.Groups[2].Value
$currPatch = [int]$parsed.Groups[3].Value

if (-not $FromTagPush -and ($tags -ccontains $tag)) {
    Write-Decision -ShouldRelease $false -ReleaseKind 'none' -VersionText $version -Tag $tag -PreviousTag $previousTag `
        -RunLinux $false -Reason "Tag $tag already exists; duplicate release skipped."
    return
}

if ($currPatch -ne 0) {
    Write-Decision -ShouldRelease $false -ReleaseKind 'none' -VersionText $version -Tag $tag -PreviousTag $previousTag `
        -RunLinux $false -Reason "Version $version is a patch version (Z != 0); daily patch versions never release (previous: $previousText)."
    return
}

if ($currMajor -eq 0 -and $currMinor -eq 0) {
    Write-Decision -ShouldRelease $false -ReleaseKind 'none' -VersionText $version -Tag $tag -PreviousTag $previousTag `
        -RunLinux $false -Reason "Version $version is not a releasable X.Y.0 or X.0.0 version."
    return
}

if ($previous) {
    $ahead = ($currMajor -gt $previous.Major) -or
        ($currMajor -eq $previous.Major -and $currMinor -gt $previous.Minor) -or
        ($currMajor -eq $previous.Major -and $currMinor -eq $previous.Minor -and $currPatch -gt $previous.Patch)
    if (-not $ahead) {
        Write-Decision -ShouldRelease $false -ReleaseKind 'none' -VersionText $version -Tag $tag -PreviousTag $previousTag `
            -RunLinux $false -Reason "Version $version is not ahead of latest stable tag $previousTag; regression skipped."
        return
    }
}

$kind = if ($currMinor -eq 0) { 'major' } else { 'minor' }
if ($ForceKind -eq 'minor' -and $kind -eq 'major') {
    Write-Decision -ShouldRelease $false -ReleaseKind 'none' -VersionText $version -Tag $tag -PreviousTag $previousTag `
        -RunLinux $false -Reason "Version $version is a major X.0.0 version and cannot be forced to minor; Linux and Windows checks are required."
    return
}
$promoted = $ForceKind -eq 'major' -and $kind -eq 'minor'
if ($promoted) { $kind = 'major' }

if ($kind -eq 'major') {
    $why = if ($promoted) { "Manual major release for $tag" } else { "Major version $tag" }
    Write-Decision -ShouldRelease $true -ReleaseKind 'major' -VersionText $version -Tag $tag -PreviousTag $previousTag `
        -RunLinux $true -Reason "$why ($previousText): run Linux and Windows checks, then publish both releases."
    return
}
Write-Decision -ShouldRelease $true -ReleaseKind 'minor' -VersionText $version -Tag $tag -PreviousTag $previousTag `
    -RunLinux $false -Reason "Minor version $tag ($previousText): publish Windows release only (Linux checks skipped)."

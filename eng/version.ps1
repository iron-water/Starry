#requires -Version 7.0
<#
.SYNOPSIS
Shows or explicitly bumps the Starry version in build/Version.props.

.DESCRIPTION
build/Version.props is the single source of truth for the four product projects.
Without -Bump the current version is written to the output stream.
With -Bump major|minor|patch the version is raised and lower positions are reset to 0
(1.2.3 becomes 2.0.0 / 1.3.0 / 1.2.4); -Bump requires a stable X.Y.Z version.
-DryRun reports the planned value without writing the file.

Only the text of the <Version> element in build/Version.props is edited, keeping
comments and formatting intact. The script never stages, commits, tags, pushes or
creates any other file.

.PARAMETER Bump
major, minor or patch.

.PARAMETER DryRun
Report the new version without modifying build/Version.props.

.EXAMPLE
pwsh -NoProfile -File eng/version.ps1
0.3.0

.EXAMPLE
pwsh -NoProfile -File eng/version.ps1 -Bump minor -DryRun
0.4.0

.EXAMPLE
pwsh -NoProfile -File eng/version.ps1 -Bump patch
0.3.1
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('major', 'minor', 'patch')]
    [string]$Bump,

    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$versionFile = Join-Path (Join-Path $repoRoot 'build') 'Version.props'
if (-not (Test-Path -LiteralPath $versionFile -PathType Leaf)) {
    throw "Version file not found: $versionFile"
}

$bytes = [IO.File]::ReadAllBytes($versionFile)
$hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
$offset = if ($hasBom) { 3 } else { 0 }
$text = [Text.Encoding]::UTF8.GetString($bytes, $offset, $bytes.Length - $offset)

# Mask XML comments with spaces (same length) so a commented-out example is never matched.
$masked = [regex]::Replace($text, '<!--[\s\S]*?-->', [System.Text.RegularExpressions.MatchEvaluator] { param($m) ' ' * $m.Length })
$versionMatches = [regex]::Matches($masked, '<Version\b[^>]*>(?<value>[^<]*)</Version>')
if ($versionMatches.Count -ne 1) {
    throw "Expected exactly one <Version> element in $versionFile but found $($versionMatches.Count)."
}
$valueGroup = $versionMatches[0].Groups['value']
$current = $valueGroup.Value.Trim()

if (-not $current) { throw "The <Version> element in $versionFile is empty." }
if (-not $Bump) {
    Write-Output $current
    return
}

$semver = [regex]::Match($current, '^(\d+)\.(\d+)\.(\d+)$')
if (-not $semver.Success) {
    throw "Version '$current' is not a stable X.Y.Z version; edit $versionFile manually."
}
$major = [int]$semver.Groups[1].Value
$minor = [int]$semver.Groups[2].Value
$patch = [int]$semver.Groups[3].Value

$next = switch ($Bump) {
    'major' { '{0}.0.0' -f ($major + 1) }
    'minor' { '{0}.{1}.0' -f $major, ($minor + 1) }
    'patch' { '{0}.{1}.{2}' -f $major, $minor, ($patch + 1) }
}

if ($DryRun) {
    Write-Host "Dry run: build/Version.props would change $current -> $next (no file written)."
    Write-Output $next
    return
}

# Replace only the version value so comments, attributes and line endings stay intact.
$updated = $text.Substring(0, $valueGroup.Index) + $next + $text.Substring($valueGroup.Index + $valueGroup.Length)
[IO.File]::WriteAllText($versionFile, $updated, [Text.UTF8Encoding]::new($hasBom))

Write-Host "Updated build/Version.props: $current -> $next"
Write-Output $next

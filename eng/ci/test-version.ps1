#requires -Version 7.0
<#
.SYNOPSIS
Self-contained checks for eng/version.ps1 and eng/ci/detect-release.ps1.

.DESCRIPTION
Copies both scripts and a fixture build/Version.props into a unique temporary directory
under the system temp folder (normally C:), exercises version viewing/bumping/-DryRun
and every release decision gate, then removes the fixture in finally.
It never writes the repository's build/Version.props, never runs git, and never touches
R: or user configuration.

.EXAMPLE
pwsh -NoProfile -File eng/ci/test-version.ps1
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$sourceVersion = Join-Path $repoRoot 'eng/version.ps1'
$sourceDetect = Join-Path $repoRoot 'eng/ci/detect-release.ps1'
foreach ($path in @($sourceVersion, $sourceDetect)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing script: $path" }
}

$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('starry-version-' + [Guid]::NewGuid().ToString('N'))
$fixtureVersion = Join-Path $fixtureRoot 'eng/version.ps1'
$fixtureDetect = Join-Path $fixtureRoot 'eng/ci/detect-release.ps1'
$fixtureProps = Join-Path $fixtureRoot 'build/Version.props'
$utf8NoBom = [Text.UTF8Encoding]::new($false)

$script:checks = 0
$script:failures = [System.Collections.Generic.List[string]]::new()

function Assert-Equal {
    param([string]$Name, $Expected, $Actual)
    $script:checks++
    $same = if ($Expected -is [bool] -or $Actual -is [bool]) {
        ([bool]$Expected) -eq ([bool]$Actual)
    } else {
        [string]$Expected -ceq [string]$Actual
    }
    if (-not $same) { $script:failures.Add("$Name - expected '$Expected', got '$Actual'") }
}

function Assert-True {
    param([string]$Name, [bool]$Condition)
    Assert-Equal -Name $Name -Expected $true -Actual $Condition
}

function Assert-Throws {
    param([string]$Name, [scriptblock]$Action)
    $script:checks++
    try {
        & $Action | Out-Null
        $script:failures.Add("$Name - expected an error, but the action succeeded")
    } catch {
    }
}

$propsTemplate = @'
<Project>
  <!-- Fixture props: keep this comment and the second property to prove formatting survives. -->
  <PropertyGroup>
    <Version Condition="'$(Version)' == ''">{0}</Version>
    <IncludeSourceRevisionInInformationalVersion>true</IncludeSourceRevisionInInformationalVersion>
  </PropertyGroup>
</Project>
'@

function Get-PropsText {
    param([string]$Version)
    ($propsTemplate -f $Version) + "`n"
}

function Set-FixtureVersion {
    param([string]$Version)
    [IO.File]::WriteAllText($fixtureProps, (Get-PropsText $Version), $utf8NoBom)
}

function Invoke-Detect {
    param([hashtable]$Arguments = @{})
    $splat = @{ RepoRoot = $fixtureRoot; ExistingTags = @() }
    foreach ($key in $Arguments.Keys) { $splat[$key] = $Arguments[$key] }
    return & $fixtureDetect @splat
}

function Assert-Decision {
    param(
        [string]$Name,
        [hashtable]$Arguments = @{},
        [string]$Version,
        [bool]$ShouldRelease,
        [string]$Kind,
        [string]$Tag,
        [string]$PreviousTag,
        [bool]$RunLinux
    )
    $d = Invoke-Detect -Arguments $Arguments
    Assert-Equal "$Name.should_release" $ShouldRelease $d.should_release
    Assert-Equal "$Name.release_kind" $Kind $d.release_kind
    Assert-Equal "$Name.version" $Version $d.version
    Assert-Equal "$Name.tag" $Tag $d.tag
    Assert-Equal "$Name.previous_tag" $PreviousTag $d.previous_tag
    Assert-Equal "$Name.run_linux" $RunLinux $d.run_linux
    Assert-True "$Name.reason" (-not [string]::IsNullOrWhiteSpace([string]$d.reason))
}

try {
    New-Item -ItemType Directory -Force -Path (Join-Path $fixtureRoot 'eng/ci'), (Join-Path $fixtureRoot 'build') | Out-Null
    Copy-Item -LiteralPath $sourceVersion -Destination $fixtureVersion
    Copy-Item -LiteralPath $sourceDetect -Destination $fixtureDetect

    # ---------- eng/version.ps1 ----------
    Set-FixtureVersion '0.3.0'
    $original = [IO.File]::ReadAllText($fixtureProps)
    $view = & $fixtureVersion 6>$null
    Assert-Equal 'view prints current version' '0.3.0' $view
    Assert-Equal 'view leaves props untouched' $original ([IO.File]::ReadAllText($fixtureProps))

    $dryMajor = & $fixtureVersion -Bump major -DryRun 6>$null
    Assert-Equal 'dry-run major' '1.0.0' $dryMajor
    Set-FixtureVersion '1.2.3'
    $beforeDry = [IO.File]::ReadAllText($fixtureProps)
    $dryMinor = & $fixtureVersion -Bump minor -DryRun 6>$null
    Assert-Equal 'dry-run minor zeroes patch' '1.3.0' $dryMinor
    $dryPatch = & $fixtureVersion -Bump patch -DryRun 6>$null
    Assert-Equal 'dry-run patch' '1.2.4' $dryPatch
    Assert-Equal 'dry-run leaves props untouched' $beforeDry ([IO.File]::ReadAllText($fixtureProps))

    $filesBefore = @(Get-ChildItem -LiteralPath $fixtureRoot -Recurse -File | ForEach-Object { $_.FullName.Substring($fixtureRoot.Length) } | Sort-Object)

    Set-FixtureVersion '1.2.3'
    $bumped = & $fixtureVersion -Bump major 6>$null
    Assert-Equal 'bump major result' '2.0.0' $bumped
    Assert-Equal 'bump major writes props' (Get-PropsText '2.0.0') ([IO.File]::ReadAllText($fixtureProps))

    Set-FixtureVersion '1.2.3'
    $bumped = & $fixtureVersion minor 6>$null
    Assert-Equal 'bump minor result' '1.3.0' $bumped
    Assert-Equal 'bump minor writes props' (Get-PropsText '1.3.0') ([IO.File]::ReadAllText($fixtureProps))

    Set-FixtureVersion '1.2.3'
    $bumped = & $fixtureVersion -Bump patch 6>$null
    Assert-Equal 'bump patch result' '1.2.4' $bumped
    Assert-Equal 'bump patch writes props' (Get-PropsText '1.2.4') ([IO.File]::ReadAllText($fixtureProps))

    Set-FixtureVersion '0.3.0'
    $bumped = & $fixtureVersion -Bump minor 6>$null
    Assert-Equal 'baseline 0.3.0 minor bump' '0.4.0' $bumped
    Assert-Equal 'baseline 0.3.0 minor bump props' (Get-PropsText '0.4.0') ([IO.File]::ReadAllText($fixtureProps))

    $filesAfter = @(Get-ChildItem -LiteralPath $fixtureRoot -Recurse -File | ForEach-Object { $_.FullName.Substring($fixtureRoot.Length) } | Sort-Object)
    Assert-Equal 'bump creates no extra files' ($filesBefore -join ';') ($filesAfter -join ';')

    Set-FixtureVersion '0.4.0-test.1'
    $preView = & $fixtureVersion 6>$null
    Assert-Equal 'view shows prerelease text' '0.4.0-test.1' $preView
    $preText = [IO.File]::ReadAllText($fixtureProps)
    Assert-Throws 'bump refuses prerelease version' { & $fixtureVersion -Bump minor 6>$null }
    Assert-Equal 'refused bump leaves props untouched' $preText ([IO.File]::ReadAllText($fixtureProps))

    [IO.File]::WriteAllText($fixtureProps, "<Project><PropertyGroup><Other>1</Other></PropertyGroup></Project>`n", $utf8NoBom)
    Assert-Throws 'view throws when <Version> is missing' { & $fixtureVersion 6>$null }

    # CLI smoke through a child pwsh process.
    Set-FixtureVersion '0.3.0'
    $cliView = & pwsh -NoProfile -File $fixtureVersion
    Assert-Equal 'CLI view exit code' 0 $LASTEXITCODE
    Assert-Equal 'CLI view output' '0.3.0' (($cliView | Out-String).Trim())
    $cliDry = & pwsh -NoProfile -File $fixtureVersion -Bump patch -DryRun
    Assert-Equal 'CLI dry-run exit code' 0 $LASTEXITCODE
    Assert-True 'CLI dry-run reports next version' (($cliDry | Out-String) -match '0\.3\.1')
    Assert-Equal 'CLI dry-run leaves props untouched' (Get-PropsText '0.3.0') ([IO.File]::ReadAllText($fixtureProps))

    # ---------- eng/ci/detect-release.ps1 ----------
    Set-FixtureVersion '0.3.0'
    Assert-Decision -Name 'first 0.3.0 with no tags is minor' -Version '0.3.0' -ShouldRelease $true -Kind 'minor' -Tag 'v0.3.0' -PreviousTag '' -RunLinux $false
    Assert-Decision -Name '0.3.0 after v0.2.0 is minor' -Version '0.3.0' -Arguments @{ ExistingTags = @('v0.2.0') } -ShouldRelease $true -Kind 'minor' -Tag 'v0.3.0' -PreviousTag 'v0.2.0' -RunLinux $false

    Set-FixtureVersion '0.3.1'
    Assert-Decision -Name '0.3.1 without v0.3.0 tag is not minor' -Version '0.3.1' -ShouldRelease $false -Kind 'none' -Tag 'v0.3.1' -PreviousTag '' -RunLinux $false
    Assert-Decision -Name '0.3.1 after v0.2.0 is refused' -Version '0.3.1' -Arguments @{ ExistingTags = @('v0.2.0') } -ShouldRelease $false -Kind 'none' -Tag 'v0.3.1' -PreviousTag 'v0.2.0' -RunLinux $false
    Assert-Decision -Name 'pushed tag v0.3.1 is still refused' -Version '0.3.1' -Arguments @{ ExistingTags = @('v0.2.0', 'v0.3.1'); FromTagPush = $true } -ShouldRelease $false -Kind 'none' -Tag 'v0.3.1' -PreviousTag 'v0.2.0' -RunLinux $false

    Set-FixtureVersion '0.4.0'
    Assert-Decision -Name '0.4.0 after v0.3.0 is minor' -Version '0.4.0' -Arguments @{ ExistingTags = @('v0.3.0') } -ShouldRelease $true -Kind 'minor' -Tag 'v0.4.0' -PreviousTag 'v0.3.0' -RunLinux $false

    Set-FixtureVersion '1.0.0'
    Assert-Decision -Name '1.0.0 after v0.9.0 is major' -Version '1.0.0' -Arguments @{ ExistingTags = @('v0.9.0') } -ShouldRelease $true -Kind 'major' -Tag 'v1.0.0' -PreviousTag 'v0.9.0' -RunLinux $true
    Assert-Decision -Name '1.0.0 after v0.3.0 is major' -Version '1.0.0' -Arguments @{ ExistingTags = @('v0.3.0') } -ShouldRelease $true -Kind 'major' -Tag 'v1.0.0' -PreviousTag 'v0.3.0' -RunLinux $true

    Set-FixtureVersion '0.3.0'
    Assert-Decision -Name 'existing v0.3.0 duplicate is refused' -Version '0.3.0' -Arguments @{ ExistingTags = @('v0.2.0', 'v0.3.0') } -ShouldRelease $false -Kind 'none' -Tag 'v0.3.0' -PreviousTag 'v0.2.0' -RunLinux $false
    Set-FixtureVersion '1.0.0'
    Assert-Decision -Name 'existing v1.0.0 duplicate is refused' -Version '1.0.0' -Arguments @{ ExistingTags = @('v1.0.0') } -ShouldRelease $false -Kind 'none' -Tag 'v1.0.0' -PreviousTag '' -RunLinux $false
    Assert-Decision -Name 'duplicate beats ForceKind major' -Version '1.0.0' -Arguments @{ ExistingTags = @('v1.0.0'); ForceKind = 'major' } -ShouldRelease $false -Kind 'none' -Tag 'v1.0.0' -PreviousTag '' -RunLinux $false

    Set-FixtureVersion '0.3.0'
    Assert-Decision -Name 'tag push v0.3.0 is minor vs v0.2.0' -Version '0.3.0' -Arguments @{ ExistingTags = @('v0.2.0', 'v0.3.0'); FromTagPush = $true } -ShouldRelease $true -Kind 'minor' -Tag 'v0.3.0' -PreviousTag 'v0.2.0' -RunLinux $false
    Set-FixtureVersion '1.0.0'
    Assert-Decision -Name 'tag push v1.0.0 is major vs v0.3.0' -Version '1.0.0' -Arguments @{ ExistingTags = @('v0.3.0', 'v1.0.0'); FromTagPush = $true } -ShouldRelease $true -Kind 'major' -Tag 'v1.0.0' -PreviousTag 'v0.3.0' -RunLinux $true

    Set-FixtureVersion '0.2.0'
    Assert-Decision -Name 'regression 0.2.0 behind v0.3.0' -Version '0.2.0' -Arguments @{ ExistingTags = @('v0.3.0') } -ShouldRelease $false -Kind 'none' -Tag 'v0.2.0' -PreviousTag 'v0.3.0' -RunLinux $false
    Set-FixtureVersion '0.3.0'
    Assert-Decision -Name 'regression 0.3.0 behind v0.4.0' -Version '0.3.0' -Arguments @{ ExistingTags = @('v0.4.0') } -ShouldRelease $false -Kind 'none' -Tag 'v0.3.0' -PreviousTag 'v0.4.0' -RunLinux $false
    Set-FixtureVersion '1.0.0'
    Assert-Decision -Name 'regression 1.0.0 behind v2.0.0' -Version '1.0.0' -Arguments @{ ExistingTags = @('v2.0.0') } -ShouldRelease $false -Kind 'none' -Tag 'v1.0.0' -PreviousTag 'v2.0.0' -RunLinux $false

    Set-FixtureVersion '0.4.0-test.1'
    Assert-Decision -Name 'prerelease 0.4.0-test.1 is refused' -Version '0.4.0-test.1' -Arguments @{ ExistingTags = @('v0.3.0') } -ShouldRelease $false -Kind 'none' -Tag 'v0.4.0-test.1' -PreviousTag 'v0.3.0' -RunLinux $false
    Set-FixtureVersion '1.0.0-rc.1'
    Assert-Decision -Name 'prerelease major 1.0.0-rc.1 is refused' -Version '1.0.0-rc.1' -Arguments @{ ExistingTags = @('v0.9.0') } -ShouldRelease $false -Kind 'none' -Tag 'v1.0.0-rc.1' -PreviousTag 'v0.9.0' -RunLinux $false
    Set-FixtureVersion '0.4'
    Assert-Decision -Name 'malformed 0.4 is refused' -Version '0.4' -ShouldRelease $false -Kind 'none' -Tag 'v0.4' -PreviousTag '' -RunLinux $false
    Set-FixtureVersion '0.0.0'
    Assert-Decision -Name '0.0.0 is refused' -Version '0.0.0' -ShouldRelease $false -Kind 'none' -Tag 'v0.0.0' -PreviousTag '' -RunLinux $false

    Set-FixtureVersion '1.0.1'
    Assert-Decision -Name 'patch 1.0.1 after v0.9.0 is not major' -Version '1.0.1' -Arguments @{ ExistingTags = @('v0.9.0') } -ShouldRelease $false -Kind 'none' -Tag 'v1.0.1' -PreviousTag 'v0.9.0' -RunLinux $false
    Set-FixtureVersion '1.1.1'
    Assert-Decision -Name 'patch 1.1.1 after v1.0.0 is refused' -Version '1.1.1' -Arguments @{ ExistingTags = @('v1.0.0') } -ShouldRelease $false -Kind 'none' -Tag 'v1.1.1' -PreviousTag 'v1.0.0' -RunLinux $false
    Set-FixtureVersion '1.1.0'
    Assert-Decision -Name '1.1.0 after v1.0.0 is minor (Windows only)' -Version '1.1.0' -Arguments @{ ExistingTags = @('v1.0.0') } -ShouldRelease $true -Kind 'minor' -Tag 'v1.1.0' -PreviousTag 'v1.0.0' -RunLinux $false

    Set-FixtureVersion '0.11.0'
    Assert-Decision -Name 'numeric tag sort picks v0.10.0' -Version '0.11.0' -Arguments @{ ExistingTags = @('v0.9.0', 'v0.10.0', 'v0.2.0') } -ShouldRelease $true -Kind 'minor' -Tag 'v0.11.0' -PreviousTag 'v0.10.0' -RunLinux $false
    Set-FixtureVersion '1.0.0'
    Assert-Decision -Name 'non-matching tags are ignored' -Version '1.0.0' -Arguments @{ ExistingTags = @('v0.10.0', 'v0.9.0', 'fufucode/v9.9.9', 'vv1.0.0', 'v1.0.0-rc.1', 'release-v3.0.0') } -ShouldRelease $true -Kind 'major' -Tag 'v1.0.0' -PreviousTag 'v0.10.0' -RunLinux $true

    Set-FixtureVersion '0.4.0'
    Assert-Decision -Name 'custom TagPrefix starry/v' -Version '0.4.0' -Arguments @{ ExistingTags = @('starry/v0.3.0', 'v9.9.9'); TagPrefix = 'starry/v' } -ShouldRelease $true -Kind 'minor' -Tag 'starry/v0.4.0' -PreviousTag 'starry/v0.3.0' -RunLinux $false

    Assert-Decision -Name 'ForceKind major promotes 0.4.0' -Version '0.4.0' -Arguments @{ ExistingTags = @('v0.3.0'); ForceKind = 'major' } -ShouldRelease $true -Kind 'major' -Tag 'v0.4.0' -PreviousTag 'v0.3.0' -RunLinux $true
    Assert-Decision -Name 'ForceKind minor keeps 0.4.0 minor' -Version '0.4.0' -Arguments @{ ExistingTags = @('v0.3.0'); ForceKind = 'minor' } -ShouldRelease $true -Kind 'minor' -Tag 'v0.4.0' -PreviousTag 'v0.3.0' -RunLinux $false
    Set-FixtureVersion '1.0.0'
    Assert-Decision -Name 'ForceKind minor cannot demote 1.0.0' -Version '1.0.0' -Arguments @{ ExistingTags = @('v0.9.0'); ForceKind = 'minor' } -ShouldRelease $false -Kind 'none' -Tag 'v1.0.0' -PreviousTag 'v0.9.0' -RunLinux $false
    Assert-Decision -Name 'ForceKind major keeps 1.0.0 major' -Version '1.0.0' -Arguments @{ ExistingTags = @('v0.9.0'); ForceKind = 'major' } -ShouldRelease $true -Kind 'major' -Tag 'v1.0.0' -PreviousTag 'v0.9.0' -RunLinux $true
    Set-FixtureVersion '0.3.1'
    Assert-Decision -Name 'ForceKind major cannot release patch 0.3.1' -Version '0.3.1' -Arguments @{ ExistingTags = @('v0.2.0'); ForceKind = 'major' } -ShouldRelease $false -Kind 'none' -Tag 'v0.3.1' -PreviousTag 'v0.2.0' -RunLinux $false
    Set-FixtureVersion '0.4.0-test.1'
    Assert-Decision -Name 'ForceKind major cannot release prerelease' -Version '0.4.0-test.1' -Arguments @{ ExistingTags = @('v0.3.0'); ForceKind = 'major' } -ShouldRelease $false -Kind 'none' -Tag 'v0.4.0-test.1' -PreviousTag 'v0.3.0' -RunLinux $false

    # Default RepoRoot resolves to the fixture root (copied eng/ci layout).
    Set-FixtureVersion '0.4.0'
    $default = & $fixtureDetect -ExistingTags @('v0.3.0')
    Assert-Equal 'default RepoRoot previous_tag' 'v0.3.0' $default.previous_tag
    Assert-Equal 'default RepoRoot release_kind' 'minor' $default.release_kind
    Assert-Equal 'default RepoRoot tag' 'v0.4.0' $default.tag

    # VersionFile relative to RepoRoot.
    [IO.File]::WriteAllText((Join-Path $fixtureRoot 'build/Custom.props'), (Get-PropsText '1.0.0'), $utf8NoBom)
    $custom = & $fixtureDetect -RepoRoot $fixtureRoot -VersionFile 'build/Custom.props' -ExistingTags @('v0.9.0')
    Assert-Equal 'VersionFile relative version' '1.0.0' $custom.version
    Assert-Equal 'VersionFile relative release_kind' 'major' $custom.release_kind

    # GithubOutput key=value lines for a release and a refusal.
    Set-FixtureVersion '1.0.0'
    $ghOut = Join-Path $fixtureRoot 'github-output-release.txt'
    $null = Invoke-Detect -Arguments @{ ExistingTags = @('v0.9.0'); GithubOutput = $ghOut }
    $lines = @(Get-Content -LiteralPath $ghOut)
    Assert-Equal 'github output line count' 7 $lines.Count
    Assert-Equal 'github output key order' 'should_release,release_kind,version,tag,previous_tag,run_linux,reason' (($lines | ForEach-Object { ($_ -split '=', 2)[0] }) -join ',')
    Assert-Equal 'github output should_release=true' 'should_release=true' $lines[0]
    Assert-Equal 'github output release_kind=major' 'release_kind=major' $lines[1]
    Assert-Equal 'github output version=1.0.0' 'version=1.0.0' $lines[2]
    Assert-Equal 'github output tag=v1.0.0' 'tag=v1.0.0' $lines[3]
    Assert-Equal 'github output previous_tag=v0.9.0' 'previous_tag=v0.9.0' $lines[4]
    Assert-Equal 'github output run_linux=true' 'run_linux=true' $lines[5]
    Assert-True 'github output reason non-empty' ($lines[6].Length -gt 'reason='.Length)

    Set-FixtureVersion '0.3.1'
    $ghOutNone = Join-Path $fixtureRoot 'github-output-none.txt'
    $null = Invoke-Detect -Arguments @{ ExistingTags = @('v0.2.0'); GithubOutput = $ghOutNone }
    $noneLines = @(Get-Content -LiteralPath $ghOutNone)
    Assert-Equal 'github output none line count' 7 $noneLines.Count
    Assert-Equal 'github output none should_release=false' 'should_release=false' $noneLines[0]
    Assert-Equal 'github output none release_kind=none' 'release_kind=none' $noneLines[1]
    Assert-Equal 'github output none previous_tag=v0.2.0' 'previous_tag=v0.2.0' $noneLines[4]
    Assert-Equal 'github output none run_linux=false' 'run_linux=false' $noneLines[5]

    # CLI smoke through a child pwsh process using -GithubOutput.
    Set-FixtureVersion '0.4.0'
    $ghCli = Join-Path $fixtureRoot 'github-output-cli.txt'
    $null = & pwsh -NoProfile -File $fixtureDetect -RepoRoot $fixtureRoot -ExistingTags v0.3.0 -GithubOutput $ghCli
    Assert-Equal 'CLI detect exit code' 0 $LASTEXITCODE
    $cliLines = @(Get-Content -LiteralPath $ghCli)
    Assert-Equal 'CLI detect should_release' 'should_release=true' $cliLines[0]
    Assert-Equal 'CLI detect release_kind' 'release_kind=minor' $cliLines[1]
    Assert-Equal 'CLI detect previous_tag' 'previous_tag=v0.3.0' $cliLines[4]

    # Invalid inputs throw.
    Assert-Throws 'missing VersionFile throws' { & $fixtureDetect -RepoRoot $fixtureRoot -VersionFile 'build/Missing.props' -ExistingTags @() }
    [IO.File]::WriteAllText($fixtureProps, "<Project><PropertyGroup><Other>1</Other></PropertyGroup></Project>`n", $utf8NoBom)
    Assert-Throws 'props without <Version> throws' { & $fixtureDetect -RepoRoot $fixtureRoot -ExistingTags @() }
}
finally {
    if (Test-Path -LiteralPath $fixtureRoot) {
        Remove-Item -LiteralPath $fixtureRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($script:failures.Count -gt 0) {
    Write-Host "FAILED: $($script:failures.Count) of $($script:checks) checks failed" -ForegroundColor Red
    foreach ($failure in $script:failures) { Write-Host " - $failure" -ForegroundColor Red }
    exit 1
}
Write-Host "PASS: $($script:checks) checks"
exit 0

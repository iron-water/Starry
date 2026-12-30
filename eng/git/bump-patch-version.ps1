<#
Automatically increments the Patch component of a stable X.Y.Z version in
build/Version.props when a commit stages build-relevant paths.

Invoked by repository-local Git hooks installed by eng/git/install-hooks.ps1:
  - pre-commit: bump before the commit is created.
  - pre-merge-commit: intentionally a no-op (see merge note below).
  - post-commit: refresh the real .git/index entry for Version.props when
    `git commit --only` committed through a temporary index, while preserving
    unrelated staged changes.

The bump is skipped when:
  - STARRY_SKIP_VERSION_BUMP=1 is set;
  - a rebase / cherry-pick / revert is in progress;
  - a merge is in progress (Git's merge commit path captures the merge tree
    before pre-merge-commit index updates become visible, so bumping there
    would leave the worktree/index dirty instead of updating the commit;
    source commits on the merged branches carry their own bumped version);
  - nothing is staged, or staged paths are only docs/benchmarks/tooling;
  - Version.props is unmerged, missing from the active index, or not yet in
    HEAD (an explicitly introduced version is preserved);
  - the staged version differs from HEAD (manual version change);
  - the version is not strict X.Y.Z (pre-release/build metadata is untouched).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidateSet('pre-commit', 'pre-merge-commit', 'post-commit')][string]$Hook,
    [string]$VersionFile = 'build/Version.props'
)

$ErrorActionPreference = 'Stop'

if ($env:STARRY_SKIP_VERSION_BUMP -eq '1') { exit 0 }

$normRel = $VersionFile.Replace('\', '/').TrimStart('/')

function Invoke-GitBytes {
    param(
        [Parameter(Mandatory = $true)][string]$WorkDir,
        [Parameter(Mandatory = $true)][string[]]$GitArgs,
        [byte[]]$StdinBytes = $null
    )
    $psi = [System.Diagnostics.ProcessStartInfo]::new('git')
    $psi.WorkingDirectory = $WorkDir
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = ($null -ne $StdinBytes)
    foreach ($arg in $GitArgs) { $psi.ArgumentList.Add($arg) }

    $proc = [System.Diagnostics.Process]::Start($psi)
    try {
        $ms = [System.IO.MemoryStream]::new()
        $copyTask = $proc.StandardOutput.BaseStream.CopyToAsync($ms)
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        if ($null -ne $StdinBytes) {
            $proc.StandardInput.BaseStream.Write($StdinBytes, 0, $StdinBytes.Length)
            $proc.StandardInput.Close()
        }
        $proc.WaitForExit()
        $copyTask.GetAwaiter().GetResult() | Out-Null
        $stderr = $stderrTask.GetAwaiter().GetResult()
        return [pscustomobject]@{
            ExitCode = $proc.ExitCode
            Bytes    = $ms.ToArray()
            Stderr   = $stderr
        }
    } finally {
        $proc.Dispose()
    }
}

function Get-GitBlobHash {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string]$Spec
    )
    $res = Invoke-GitBytes -WorkDir $RepoRoot -GitArgs @('rev-parse', '--verify', '--quiet', $Spec)
    if ($res.ExitCode -ne 0) { return $null }
    $hash = [System.Text.Encoding]::ASCII.GetString($res.Bytes).Trim()
    if ([string]::IsNullOrWhiteSpace($hash)) { return $null }
    return $hash
}

function Get-GitPath {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string]$Name
    )
    $res = Invoke-GitBytes -WorkDir $RepoRoot -GitArgs @('rev-parse', '--git-path', $Name)
    if ($res.ExitCode -ne 0) { return $null }
    $raw = [System.Text.Encoding]::UTF8.GetString($res.Bytes).Trim()
    if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
    if ([System.IO.Path]::IsPathRooted($raw)) { return $raw }
    return [System.IO.Path]::GetFullPath((Join-Path $RepoRoot $raw))
}

function Test-HasHeadCommit {
    param([Parameter(Mandatory = $true)][string]$RepoRoot)
    $res = Invoke-GitBytes -WorkDir $RepoRoot -GitArgs @('rev-parse', '--verify', '--quiet', 'HEAD')
    return ($res.ExitCode -eq 0)
}

function Parse-VersionPropsText {
    param([byte[]]$Bytes)
    if ($null -eq $Bytes -or $Bytes.Length -eq 0) { return $null }
    $hasBom = ($Bytes.Length -ge 3 -and $Bytes[0] -eq 0xEF -and $Bytes[1] -eq 0xBB -and $Bytes[2] -eq 0xBF)
    $enc = [System.Text.UTF8Encoding]::new($hasBom)
    $text = if ($hasBom) { $enc.GetString($Bytes, 3, $Bytes.Length - 3) } else { $enc.GetString($Bytes) }

    $m = [regex]::Match($text, '(<Version\b[^>]*>)([^<]*)(</Version>)')
    if (-not $m.Success) { return $null }

    $verGroup = $m.Groups[2]
    $rawVer = $verGroup.Value.Trim()
    $sm = [regex]::Match($rawVer, '^(\d+)\.(\d+)\.(\d+)$')
    return [pscustomobject]@{
        Text       = $text
        HasBom     = $hasBom
        ValueStart = $verGroup.Index
        ValueLen   = $verGroup.Length
        RawVersion = $rawVer
        IsPureXyz  = $sm.Success
        Major      = if ($sm.Success) { [int]$sm.Groups[1].Value } else { -1 }
        Minor      = if ($sm.Success) { [int]$sm.Groups[2].Value } else { -1 }
        Patch      = if ($sm.Success) { [int]$sm.Groups[3].Value } else { -1 }
    }
}

function Get-BumpedText {
    param(
        [Parameter(Mandatory = $true)]$Parsed,
        [Parameter(Mandatory = $true)][string]$NextVersion
    )
    return $Parsed.Text.Substring(0, $Parsed.ValueStart) +
        $NextVersion +
        $Parsed.Text.Substring($Parsed.ValueStart + $Parsed.ValueLen)
}

$cwd = (Get-Location).Path
$topRes = Invoke-GitBytes -WorkDir $cwd -GitArgs @('rev-parse', '--show-toplevel')
if ($topRes.ExitCode -ne 0) { exit 0 }
$top = [System.IO.Path]::GetFullPath([System.Text.Encoding]::UTF8.GetString($topRes.Bytes).Trim())
if ([string]::IsNullOrWhiteSpace($top)) { exit 0 }

$absVersionFile = Join-Path $top $normRel
if (-not (Test-Path -LiteralPath $absVersionFile -PathType Leaf)) { exit 0 }

if ($Hook -eq 'post-commit') {
    # Always inspect/refresh the real repository index, not a temporary index
    # left over from `git commit --only <paths>`.
    Remove-Item Env:GIT_INDEX_FILE -ErrorAction SilentlyContinue

    $headBlob = Get-GitBlobHash -RepoRoot $top -Spec "HEAD:${normRel}"
    $prevBlob = Get-GitBlobHash -RepoRoot $top -Spec "HEAD~1:${normRel}"
    $idxBlob = Get-GitBlobHash -RepoRoot $top -Spec ":${normRel}"
    if ($headBlob -and $prevBlob -and $idxBlob -and ($headBlob -ne $prevBlob) -and ($idxBlob -eq $prevBlob)) {
        # The commit bumped Version.props, and the real index still points at the
        # pre-commit blob: advance only that entry to HEAD, preserving worktree
        # and any intentionally staged Version.props contents.
        Invoke-GitBytes -WorkDir $top -GitArgs @('reset', '-q', 'HEAD', '--', $normRel) | Out-Null
    }
    exit 0
}

# pre-commit / pre-merge-commit handling
if ($Hook -eq 'pre-merge-commit') {
    # Git's merge commit path captures the merge tree before this hook runs, so
    # index edits made here would be absent from the merge commit and would leave
    # the worktree/index dirty. Merge commits therefore keep the stable version
    # produced by the source commits on the merged branches.
    exit 0
}

# MERGE_HEAD is included deliberately for `git commit` concluding a merge.
foreach ($markerName in @('rebase-merge', 'rebase-apply', 'CHERRY_PICK_HEAD', 'REVERT_HEAD', 'MERGE_HEAD')) {
    $markerPath = Get-GitPath -RepoRoot $top -Name $markerName
    if ($markerPath -and (Test-Path -LiteralPath $markerPath)) { exit 0 }
}

$unmergedRes = Invoke-GitBytes -WorkDir $top -GitArgs @('ls-files', '--unmerged', '--', $normRel)
if ($unmergedRes.ExitCode -eq 0 -and $unmergedRes.Bytes.Length -gt 0) { exit 0 }

$stagedRes = Invoke-GitBytes -WorkDir $top -GitArgs @('-c', 'core.quotePath=false', 'diff', '--cached', '--name-only', '-z', '--no-renames')
if ($stagedRes.ExitCode -ne 0) { exit 0 }
$stagedNames = @()
if ($stagedRes.Bytes.Length -gt 0) {
    $decoded = [System.Text.Encoding]::UTF8.GetString($stagedRes.Bytes)
    $stagedNames = @($decoded.Split([char[]]@([char]0), [System.StringSplitOptions]::RemoveEmptyEntries) | Where-Object { $_ -ne '' })
}
if ($stagedNames.Count -eq 0) { exit 0 }

$touchesBuildInputs = $false
foreach ($stagedPath in $stagedNames) {
    if ($stagedPath -match '^(?:src/|tests/|build/)|^(?:Starry\.sln|global\.json|Directory\.Build\.(?:props|targets)|Directory\.Packages\.props)$') {
        $touchesBuildInputs = $true
        break
    }
}
if (-not $touchesBuildInputs) { exit 0 }

# Read the version from the active commit index only. A missing entry means
# Version.props was staged for deletion or not staged at all: leave it alone.
$stagedPropsRes = Invoke-GitBytes -WorkDir $top -GitArgs @('cat-file', 'blob', ":${normRel}")
if ($stagedPropsRes.ExitCode -ne 0) { exit 0 }
$stagedParsed = Parse-VersionPropsText -Bytes $stagedPropsRes.Bytes
if ($null -eq $stagedParsed -or -not $stagedParsed.IsPureXyz) { exit 0 }

if (-not (Test-HasHeadCommit -RepoRoot $top)) { exit 0 }
$headPropsRes = Invoke-GitBytes -WorkDir $top -GitArgs @('cat-file', 'blob', "HEAD:${normRel}")
if ($headPropsRes.ExitCode -ne 0) { exit 0 }
$headParsed = Parse-VersionPropsText -Bytes $headPropsRes.Bytes
if ($null -eq $headParsed -or -not $headParsed.IsPureXyz) { exit 0 }

# Respect explicit version edits staged in this commit (minor/major release,
# manual patch, promoting a pre-release, etc.).
if ($stagedParsed.RawVersion -ne $headParsed.RawVersion) { exit 0 }

$nextVersion = "$($stagedParsed.Major).$($stagedParsed.Minor).$($stagedParsed.Patch + 1)"

# Check whether the working tree Version.props differs from the active commit
# index (for example an unstaged manual edit). If so, update only the blob in
# the active index and leave the working tree untouched.
$diffRes = Invoke-GitBytes -WorkDir $top -GitArgs @('diff', '--quiet', '--', $normRel)
$worktreeMatchesIndex = ($diffRes.ExitCode -eq 0)

if ($worktreeMatchesIndex) {
    $wtBytes = [System.IO.File]::ReadAllBytes($absVersionFile)
    $wtParsed = Parse-VersionPropsText -Bytes $wtBytes
    if ($null -eq $wtParsed) { exit 0 }

    $updatedWtText = Get-BumpedText -Parsed $wtParsed -NextVersion $nextVersion
    $enc = [System.Text.UTF8Encoding]::new($wtParsed.HasBom)
    [System.IO.File]::WriteAllText($absVersionFile, $updatedWtText, $enc)

    $addRes = Invoke-GitBytes -WorkDir $top -GitArgs @('add', '--', $normRel)
    if ($addRes.ExitCode -ne 0) {
        throw "Failed to stage bumped ${normRel} (git add exit $($addRes.ExitCode)): $($addRes.Stderr)"
    }
} else {
    $updatedBlobText = Get-BumpedText -Parsed $stagedParsed -NextVersion $nextVersion
    $enc = [System.Text.UTF8Encoding]::new($stagedParsed.HasBom)
    $blobBytes = $enc.GetBytes($updatedBlobText)
    if ($stagedParsed.HasBom) {
        $preamble = $enc.GetPreamble()
        $combined = [byte[]]::new($preamble.Length + $blobBytes.Length)
        [Array]::Copy($preamble, 0, $combined, 0, $preamble.Length)
        [Array]::Copy($blobBytes, 0, $combined, $preamble.Length, $blobBytes.Length)
        $blobBytes = $combined
    }

    $hashRes = Invoke-GitBytes -WorkDir $top -GitArgs @('hash-object', '-w', '--stdin', "--path=$normRel") -StdinBytes $blobBytes
    if ($hashRes.ExitCode -ne 0) { throw "git hash-object failed: $($hashRes.Stderr)" }
    $newSha = [System.Text.Encoding]::ASCII.GetString($hashRes.Bytes).Trim()
    $updRes = Invoke-GitBytes -WorkDir $top -GitArgs @('update-index', '--cacheinfo', "100644,$newSha,$normRel")
    if ($updRes.ExitCode -ne 0) {
        throw "git update-index failed for ${normRel} (exit $($updRes.ExitCode)): $($updRes.Stderr)"
    }
}

Write-Host "[auto-version] ${normRel}: $($stagedParsed.RawVersion) -> $nextVersion"
exit 0

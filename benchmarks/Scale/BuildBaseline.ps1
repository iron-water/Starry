# Reconstruct the pre-tuning library pinned by benchmarks/Scale/results/baseline.csv
# without touching the worktree, the archived results or the current sources.
#
# The reverse patch was authored against the delivery snapshot e31ecff, which is also
# the revision whose 14 patched files are sealed by results/baseline.csv. The snapshot
# is extracted from git history (read-only); the patch is applied to that copy and its
# SHA-256 digests are checked against the archived baseline.csv before anything else.
# Only after that check, the Stage-0 rename (FuFuReFS -> Starry, ReFS -> Trees) is
# applied mechanically to the verified bytes so the current driver, which calls
# Trees.* in namespace Starry, can link against the reconstructed library. The rename
# is name-only; the archived digests still anchor tamper checking on the original bytes.
#
# Baseline sources that no longer match the patch fail loudly instead of silently
# producing a different "baseline". Use -VerifyOnly to reproduce and verify the bytes
# without building; it is also the quick way to check this file after a source change.
param(
    [switch] $VerifyOnly
)
$ErrorActionPreference = 'Stop'
$pinned = 'e31ecff08c01e2e52c3b273d62ab3fe551ddfc82'
$patchRelative = 'benchmarks/Scale/restore-baseline.patch'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$relative = 'artifacts/scale-' + [guid]::NewGuid().ToString('N')
$temp = Join-Path $repo $relative
$original = New-Item -ItemType Directory -Path (Join-Path $temp 'original') -Force
$starry = New-Item -ItemType Directory -Path (Join-Path $temp 'starry') -Force
$utf8 = New-Object System.Text.UTF8Encoding($false)
$patchPath = Join-Path $PSScriptRoot 'restore-baseline.patch'

function Get-GitText([string[]] $arguments) {
    $text = (& git -C $repo @arguments) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "git $($arguments -join ' ') failed ($LASTEXITCODE)" }
    return $text + "`n"
}

try {
    if (-not (Test-Path -LiteralPath (Join-Path $repo '.git'))) { throw "Not a git checkout: $repo" }
    & git -C $repo rev-parse --verify --quiet "$pinned^{commit}" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Pinned delivery snapshot $pinned is missing; keep the history that produced baseline.csv" }

    # The sealed patch must be the historical blob, not a re-branded rewrite of it.
    $sealedPatch = (& git -C $repo rev-parse "$($pinned):$patchRelative").Trim()
    $localPatch = (& git -C $repo hash-object -- $patchPath).Trim()
    if ($LASTEXITCODE -ne 0 -or $localPatch -ne $sealedPatch) {
        throw "restore-baseline.patch does not match the sealed historical blob ($sealedPatch)"
    }

    # 1) Materialize the pinned pre-rename sources (read-only git; no worktree changes).
    $tree = & git -C $repo ls-tree -r --name-only $pinned -- 'src/FuFuReFS'
    if ($LASTEXITCODE -ne 0 -or @($tree).Count -eq 0) { throw "Pinned sources are missing: $pinned src/FuFuReFS" }
    $sources = @($tree | Where-Object { $_ -like '*.cs' })
    if ($sources.Count -eq 0) { throw "Pinned snapshot has no C# sources: $pinned" }
    foreach ($path in $sources) {
        $name = Split-Path -Leaf $path
        $text = Get-GitText @('show', "${pinned}:$path")
        [IO.File]::WriteAllText((Join-Path $original $name), $text.Replace("`r`n", "`n"), $utf8)
    }
    $project = Get-GitText @('show', "${pinned}:src/FuFuReFS/FuFuReFS.csproj")
    [IO.File]::WriteAllText((Join-Path $original 'FuFuReFS.csproj'), $project.Replace("`r`n", "`n"), $utf8)

    # 2) Apply the historical reverse patch and verify the sealed per-file hashes.
    & git -C $repo -c core.autocrlf=false apply --no-index "--directory=$relative/original" -p1 $patchPath
    if ($LASTEXITCODE -ne 0) { throw 'Baseline patch does not match the pinned delivery snapshot' }
    $expected = @(Import-Csv -LiteralPath (Join-Path $PSScriptRoot 'results/baseline.csv'))
    $patched = @(Get-ChildItem -Path (Join-Path $original '*.cs'))
    if ($patched.Count -ne $expected.Count) { throw "Unexpected baseline source set: $($patched.Count) files, expected $($expected.Count)" }
    foreach ($source in $expected) {
        $file = Join-Path $original $source.Name
        if (-not (Test-Path -LiteralPath $file)) { throw "Missing baseline source $($source.Name)" }
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $source.Hash) {
            throw "Baseline source does not match the archived digest: $($source.Name)"
        }
    }

    # 3) Stage-0 name-only rename of the verified bytes (FuFuReFS -> Starry, ReFS -> Trees).
    #    The replacement list matches the repository rename: namespace, static class, member
    #    accesses, the ContentStore version marker and the TreeLinks temporary prefix. Mentions
    #    of the ReFS file system and sentence-ending text are left untouched.
    $renamed = 0
    foreach ($source in $patched) {
        $text = [IO.File]::ReadAllText($source.FullName).Replace("`r`n", "`n")
        $text = $text.Replace('namespace FuFuReFS;', 'namespace Starry;')
        $text = $text.Replace('public static partial class ReFS', 'public static partial class Trees')
        $text = [regex]::Replace($text, '(?<![A-Za-z0-9_])ReFS\.(?=[A-Za-z_])', 'Trees.')
        $text = $text.Replace('"FuFuReFS/1/SHA256"', '"Starry/1/SHA256"')
        $text = $text.Replace('".fufurefs-"', '".starry-"')
        $name = if ($source.Name -eq 'ReFS.cs') { 'Trees.cs' } else { $source.Name }
        [IO.File]::WriteAllText((Join-Path $starry $name), $text, $utf8)
        $renamed++
    }
    foreach ($source in Get-ChildItem -Path (Join-Path $starry '*.cs')) {
        $text = [IO.File]::ReadAllText($source.FullName)
        if ($text -match 'namespace FuFuReFS;' -or $text -match 'public static partial class ReFS' -or
            $text -match '(?<![A-Za-z0-9_])ReFS\.[A-Za-z_]') {
            throw "Stage-0 rename is incomplete: $($source.Name)"
        }
    }
    if (-not (Test-Path -LiteralPath (Join-Path $starry 'Trees.cs'))) { throw 'Stage-0 rename is incomplete: Trees.cs missing' }
    $libraryProject = [IO.File]::ReadAllText((Join-Path $original 'FuFuReFS.csproj'))
    $libraryProject = $libraryProject.Replace('net8.0', 'net11.0').Replace('FuFuReFS', 'Starry')
    [IO.File]::WriteAllText((Join-Path $starry 'Starry.csproj'), $libraryProject, $utf8)

    $provenance = [ordered]@{
        pinned = $pinned
        patch_blob = $sealedPatch
        baseline_csv_sha256 = (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'results/baseline.csv') -Algorithm SHA256).Hash.ToLower()
        verified_files = $expected.Count
        renamed_files = $renamed
        rename = 'FuFuReFS->Starry, ReFS->Trees (name-only, applied after digest verification)'
        build = if ($VerifyOnly) { 'skipped (-VerifyOnly)' } else { 'lib/Starry.dll + client/Scale.dll' }
        generated = [DateTime]::UtcNow.ToString('o')
    }
    [IO.File]::WriteAllText((Join-Path $temp 'provenance.json'), ($provenance | ConvertTo-Json -Depth 4), $utf8)

    # 4) Build the baseline library and the current client against it.
    if ($VerifyOnly) {
        Write-Host "Baseline reproduction verified in $temp (builds skipped: -VerifyOnly)"
    }
    else {
        dotnet build (Join-Path $starry 'Starry.csproj') -c Release -warnaserror -o (Join-Path $temp 'lib')
        if ($LASTEXITCODE -ne 0) { throw 'Baseline library build failed' }
        dotnet build $PSScriptRoot -c Release -warnaserror "-p:Baseline=$(Join-Path $temp 'lib/Starry.dll')" -o (Join-Path $temp 'client')
        if ($LASTEXITCODE -ne 0) { throw 'Baseline client build failed' }
        Write-Host "Verified baseline client in $temp/client/Scale.dll"
    }
}
catch {
    Write-Host "Baseline reproduction failed; the partial tree is left in $temp for inspection."
    throw
}
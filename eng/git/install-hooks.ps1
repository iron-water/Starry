<#
Installs repository-local Git hooks (pre-commit, pre-merge-commit, post-commit)
that run eng/git/bump-patch-version.ps1 for Starry's automatic patch versioning.

- Idempotent: the managed marker block is replaced on every run.
- Preserves user-authored hook content, inserting the managed block before a
  trailing `exit 0` so existing checks still run first.
- Only writes inside the repository's own Git hooks directory.
- Invokes pwsh 7 without an ExecutionPolicy override.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
} else {
    if (-not (Test-Path -LiteralPath $RepoRoot -PathType Container)) {
        throw "Repository root not found: $RepoRoot"
    }
    $RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path
}

$commonOut = @(& git -C $RepoRoot rev-parse --git-common-dir 2>$null)
if ($LASTEXITCODE -ne 0 -or $commonOut.Count -eq 0 -or [string]::IsNullOrWhiteSpace(($commonOut -join ''))) {
    throw "Not a Git repository: $RepoRoot"
}
$commonRaw = ($commonOut -join "`n").Trim()
$commonDir = if ([System.IO.Path]::IsPathRooted($commonRaw)) { $commonRaw } else { Join-Path $RepoRoot $commonRaw }
$hooksDir = Join-Path ([System.IO.Path]::GetFullPath($commonDir)) 'hooks'
New-Item -ItemType Directory -Force -Path $hooksDir | Out-Null

$markerBegin = '# >>> STARRY-AUTO-PATCH-HOOK >>>'
$markerEnd = '# <<< STARRY-AUTO-PATCH-HOOK <<<'

$blockTemplate = @'
# >>> STARRY-AUTO-PATCH-HOOK >>>
_STARRY_TOP="$(git rev-parse --show-toplevel 2>/dev/null)"
if [ -n "$_STARRY_TOP" ] && [ -f "$_STARRY_TOP/eng/git/bump-patch-version.ps1" ]; then
    if ! command -v pwsh >/dev/null 2>&1; then
        echo "Starry version hook requires PowerShell 7 (pwsh) on PATH." >&2
        exit 1
    fi
    pwsh -NoProfile -File "$_STARRY_TOP/eng/git/bump-patch-version.ps1" -Hook __MODE__
    _starry_rc=$?
    if [ $_starry_rc -ne 0 ]; then
        exit $_starry_rc
    fi
fi
# <<< STARRY-AUTO-PATCH-HOOK <<<
'@

function Install-ManagedHook {
    param(
        [Parameter(Mandatory = $true)][string]$HookFileName,
        [Parameter(Mandatory = $true)][ValidateSet('pre-commit', 'pre-merge-commit', 'post-commit')][string]$Mode
    )

    $hookPath = Join-Path $hooksDir $HookFileName
    $existing = ''
    if (Test-Path -LiteralPath $hookPath -PathType Leaf) {
        $existing = [System.IO.File]::ReadAllText($hookPath)
        $pattern = [regex]::Escape($markerBegin) + '[\s\S]*?' + [regex]::Escape($markerEnd) + '\r?\n?'
        $existing = [regex]::Replace($existing, $pattern, '')
    }

    $normalized = $existing.Replace("`r`n", "`n").Replace("`r", "`n").TrimEnd()
    $block = $blockTemplate.Replace("`r`n", "`n").Replace('__MODE__', $Mode).Trim()

    if ([string]::IsNullOrWhiteSpace($normalized)) {
        $finalText = "#!/bin/sh`n$block`nexit 0`n"
    } else {
        if (-not $normalized.StartsWith('#!')) {
            $normalized = "#!/bin/sh`n$normalized"
        }
        $trailingExit = '(?m)^[ \t]*exit[ \t]+0[ \t]*(?:#[^\n]*)?\s*\z'
        if ($normalized -match $trailingExit) {
            # MatchEvaluator avoids treating `$` in the managed block as regex substitution syntax.
            $finalText = [regex]::Replace($normalized, $trailingExit, { param($m) "$block`nexit 0" }) + "`n"
        } else {
            $finalText = "$normalized`n$block`n"
        }
    }

    [System.IO.File]::WriteAllText($hookPath, $finalText, [System.Text.UTF8Encoding]::new($false))
    if (-not $IsWindows) {
        & chmod +x $hookPath
        if ($LASTEXITCODE -ne 0) { throw "Failed to mark hook executable: $hookPath" }
    }
    Write-Host "Installed hook: $hookPath ($Mode)"
}

Install-ManagedHook -HookFileName 'pre-commit' -Mode 'pre-commit'
Install-ManagedHook -HookFileName 'pre-merge-commit' -Mode 'pre-merge-commit'
Install-ManagedHook -HookFileName 'post-commit' -Mode 'post-commit'

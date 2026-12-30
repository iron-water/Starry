<#
Self-contained functional tests for Starry's Git version hooks.

Every test creates a fresh temporary Git repository under the system temp
directory, copies eng/git/{install-hooks,bump-patch-version}.ps1 into it, and
exercises real commits. User/system Git config is isolated via GIT_CONFIG_*
environment overrides. The temporary directory is always removed in a finally
block; nothing is installed, staged, or committed in the host repository.

Usage: pwsh -NoProfile -File eng/git/test-hooks.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$script:SourceDir = $PSScriptRoot
$script:PwshExe = (Get-Command pwsh -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$script:TestRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('starry-git-hook-tests-' + [Guid]::NewGuid().ToString('N'))

$envNamesToRestore = @(
    'GIT_CONFIG_GLOBAL',
    'GIT_CONFIG_NOSYSTEM',
    'GIT_DIR',
    'GIT_WORK_TREE',
    'GIT_INDEX_FILE',
    'STARRY_SKIP_VERSION_BUMP'
)
$savedEnv = @{}
foreach ($name in $envNamesToRestore) {
    $savedEnv[$name] = [Environment]::GetEnvironmentVariable($name)
}

function Set-ProcessEnv {
    param([string]$Name, $Value)
    if ($null -eq $Value) {
        Remove-Item -Path ("Env:" + $Name) -ErrorAction SilentlyContinue
    } else {
        [Environment]::SetEnvironmentVariable($Name, [string]$Value)
    }
}

function Assert-Equal {
    param($Expected, $Actual, [string]$Message)
    if ([string]$Expected -cne [string]$Actual) {
        throw ("FAIL: {0} (expected '{1}', actual '{2}')" -f $Message, $Expected, $Actual)
    }
}

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw "FAIL: $Message" }
}

function Get-OutputLines {
    param([string]$Text)
    if ([string]::IsNullOrEmpty($Text)) { return @() }
    return @($Text -split "`n" | ForEach-Object { $_.TrimEnd("`r") } | Where-Object { $_ -ne '' })
}

function Assert-LinesEqual {
    param([string[]]$Expected, [string[]]$Actual, [string]$Message)
    $e = (@($Expected) | Sort-Object) -join '|'
    $a = (@($Actual) | Sort-Object) -join '|'
    if ($e -cne $a) {
        throw ("FAIL: {0} (expected [{1}], actual [{2}])" -f $Message, $e, $a)
    }
}

function Invoke-Git {
    param(
        [Parameter(Mandatory = $true)][string]$Repo,
        [Parameter(Mandatory = $true)][string[]]$GitArgs
    )
    $output = @(& git -C $Repo @GitArgs 2>&1)
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        throw ("git {0} failed (exit {1}): {2}" -f ($GitArgs -join ' '), $code, ($output -join "`n"))
    }
    return ($output -join "`n")
}

function Invoke-GitCapture {
    param(
        [Parameter(Mandatory = $true)][string]$Repo,
        [Parameter(Mandatory = $true)][string[]]$GitArgs
    )
    $output = @(& git -C $Repo @GitArgs 2>&1)
    return [pscustomobject]@{
        ExitCode = $LASTEXITCODE
        Output   = ($output -join "`n")
    }
}

function Get-VersionPropsText {
    param([Parameter(Mandatory = $true)][string]$Version)
    $lines = @(
        '<Project>',
        '  <!-- Shared by the four product projects, including source-only vendor checkouts. -->',
        '  <PropertyGroup>',
        '    <Version Condition="''$(Version)'' == ''''">__VERSION__</Version>',
        '    <IncludeSourceRevisionInInformationalVersion>true</IncludeSourceRevisionInInformationalVersion>',
        '  </PropertyGroup>',
        '</Project>'
    )
    return (($lines -join "`n").Replace('__VERSION__', $Version)) + "`n"
}

function Set-RepoFile {
    param(
        [Parameter(Mandatory = $true)][string]$Repo,
        [Parameter(Mandatory = $true)][string]$RelativePath,
        [Parameter(Mandatory = $true)][string]$Content
    )
    $full = Join-Path $Repo ($RelativePath.Replace('/', '\'))
    $parent = Split-Path -Parent $full
    if (-not (Test-Path -LiteralPath $parent -PathType Container)) {
        New-Item -ItemType Directory -Force -Path $parent | Out-Null
    }
    [System.IO.File]::WriteAllText($full, $Content, [System.Text.UTF8Encoding]::new($false))
}

function Get-VersionFromText {
    param([string]$Text, [string]$What)
    $m = [regex]::Match($Text, '<Version\b[^>]*>([^<]*)</Version>')
    if (-not $m.Success) { throw "No <Version> element found in $What" }
    return $m.Groups[1].Value.Trim()
}

function Get-WorktreeVersion {
    param([string]$Repo)
    $path = Join-Path $Repo 'build\Version.props'
    return Get-VersionFromText -Text ([System.IO.File]::ReadAllText($path)) -What $path
}

function Get-HeadFileText {
    param([string]$Repo, [string]$RelativePath)
    return Invoke-Git -Repo $Repo -GitArgs @('show', "HEAD:$RelativePath")
}

function Get-HeadVersion {
    param([string]$Repo)
    return Get-VersionFromText -Text (Get-HeadFileText -Repo $Repo -RelativePath 'build/Version.props') -What 'HEAD:build/Version.props'
}

function Get-IndexVersion {
    param([string]$Repo)
    $text = Invoke-Git -Repo $Repo -GitArgs @('show', ':build/Version.props')
    return Get-VersionFromText -Text $text -What ':build/Version.props'
}

function Get-StatusLines {
    param([string]$Repo)
    return @(Get-OutputLines -Text (Invoke-Git -Repo $Repo -GitArgs @('status', '--porcelain=v1')))
}

function New-RawRepo {
    param([Parameter(Mandatory = $true)][string]$Name)
    $repo = Join-Path $script:TestRoot $Name
    if (Test-Path -LiteralPath $repo) { Remove-Item -LiteralPath $repo -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $repo | Out-Null

    $initOutput = @(& git init -q -b main $repo 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw "git init failed for '$repo': $($initOutput -join "`n")"
    }

    $null = Invoke-Git -Repo $repo -GitArgs @('config', '--local', 'user.name', 'Starry Hook Test')
    $null = Invoke-Git -Repo $repo -GitArgs @('config', '--local', 'user.email', 'starry-hook-test@example.invalid')
    $null = Invoke-Git -Repo $repo -GitArgs @('config', '--local', 'commit.gpgsign', 'false')
    $null = Invoke-Git -Repo $repo -GitArgs @('config', '--local', 'core.autocrlf', 'false')
    $null = Invoke-Git -Repo $repo -GitArgs @('config', '--local', 'core.quotepath', 'false')

    $destDir = Join-Path $repo 'eng\git'
    New-Item -ItemType Directory -Force -Path $destDir | Out-Null
    Copy-Item -LiteralPath (Join-Path $script:SourceDir 'bump-patch-version.ps1') -Destination (Join-Path $destDir 'bump-patch-version.ps1')
    Copy-Item -LiteralPath (Join-Path $script:SourceDir 'install-hooks.ps1') -Destination (Join-Path $destDir 'install-hooks.ps1')
    return $repo
}

function Install-TestHooks {
    param([string]$Repo, [switch]$PassRepoRoot)
    $installer = Join-Path $Repo 'eng\git\install-hooks.ps1'
    $pwshArgs = @('-NoProfile', '-File', $installer)
    if ($PassRepoRoot) { $pwshArgs += @('-RepoRoot', $Repo) }
    $output = @(& $script:PwshExe @pwshArgs 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw "install-hooks.ps1 failed (exit $LASTEXITCODE): $($output -join "`n")"
    }
}

function Invoke-BumpScriptAt {
    param([string]$Repo, [string]$Hook)
    Push-Location -LiteralPath $Repo
    try {
        $output = @(& $script:PwshExe -NoProfile -File (Join-Path $Repo 'eng\git\bump-patch-version.ps1') -Hook $Hook 2>&1)
        $code = $LASTEXITCODE
    } finally {
        Pop-Location
    }
    if ($code -ne 0) {
        throw "bump-patch-version.ps1 -Hook $Hook failed (exit $code): $($output -join "`n")"
    }
}

function Invoke-GitWithSkipEnv {
    param(
        [string]$Repo,
        [string]$Message,
        [string[]]$ExtraCommitArgs = @()
    )
    $previous = [Environment]::GetEnvironmentVariable('STARRY_SKIP_VERSION_BUMP')
    Set-ProcessEnv -Name 'STARRY_SKIP_VERSION_BUMP' -Value '1'
    try {
        $commitArgs = @('commit', '-q', '-m', $Message) + $ExtraCommitArgs
        return Invoke-Git -Repo $Repo -GitArgs $commitArgs
    } finally {
        Set-ProcessEnv -Name 'STARRY_SKIP_VERSION_BUMP' -Value $previous
    }
}

function New-BaselineRepo {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [string]$Version = '0.3.0',
        [switch]$HooksBeforeBaseline
    )
    $repo = New-RawRepo -Name $Name
    Set-RepoFile $repo 'build/Version.props' (Get-VersionPropsText -Version $Version)
    Set-RepoFile $repo 'src/App.cs' "namespace Starry; public sealed class App { public int Value => 0; }`n"
    Set-RepoFile $repo 'tests/AppTests.cs' "namespace Starry.Tests; public sealed class AppTests { }`n"
    Set-RepoFile $repo 'docs/note.md' "note`n"
    Set-RepoFile $repo 'benchmarks/bench.txt' "bench`n"
    Set-RepoFile $repo 'README.md' "readme`n"
    Set-RepoFile $repo 'Starry.sln' "Microsoft Visual Studio Solution File, Format Version 12.00`n"
    Set-RepoFile $repo 'global.json' ('{' + "`n" + '  "sdk": {' + "`n" + '    "version": "11.0.100"' + "`n" + '  }' + "`n" + '}' + "`n")
    Set-RepoFile $repo 'eng/tool.ps1' "Write-Output 'tool'`n"
    Set-RepoFile $repo 'scripts/ci/tool.ps1' "Write-Output 'ci'`n"

    if ($HooksBeforeBaseline) { Install-TestHooks -Repo $repo }
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '-A')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'baseline')
    if (-not $HooksBeforeBaseline) { Install-TestHooks -Repo $repo }

    Assert-Equal -Expected $Version -Actual (Get-HeadVersion -Repo $repo) -Message "baseline HEAD version in $Name"
    Assert-Equal -Expected $Version -Actual (Get-WorktreeVersion -Repo $repo) -Message "baseline worktree version in $Name"
    return $repo
}

function Test-InstallHooksPreservesUserHooksAndIsIdempotent {
    $repo = New-RawRepo -Name 'install-hooks'
    Set-RepoFile $repo 'build/Version.props' (Get-VersionPropsText -Version '0.3.0')
    Set-RepoFile $repo 'src/App.cs' "class App { int V => 0; }`n"
    Set-RepoFile $repo 'docs/note.md' "note`n"

    $hooksDir = Join-Path $repo '.git\hooks'
    New-Item -ItemType Directory -Force -Path $hooksDir | Out-Null
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)

    $userPre = @(
        '#!/bin/sh',
        'echo user-pre-commit >> "$(git rev-parse --show-toplevel)/user-hook.log"',
        'exit 0'
    ) -join "`n"
    [System.IO.File]::WriteAllText((Join-Path $hooksDir 'pre-commit'), $userPre + "`n", $utf8NoBom)

    $userPost = @(
        '#!/bin/sh',
        'echo user-post-commit >> "$(git rev-parse --show-toplevel)/user-hook.log"'
    ) -join "`n"
    [System.IO.File]::WriteAllText((Join-Path $hooksDir 'post-commit'), $userPost + "`n", $utf8NoBom)

    $unrelated = "#!/bin/sh`necho keep-me`n"
    [System.IO.File]::WriteAllText((Join-Path $hooksDir 'pre-push'), $unrelated, $utf8NoBom)

    Install-TestHooks -Repo $repo

    $markerBegin = '# >>> STARRY-AUTO-PATCH-HOOK >>>'
    $markerEnd = '# <<< STARRY-AUTO-PATCH-HOOK <<<'
    $expectedModes = @{
        'pre-commit'       = 'pre-commit'
        'pre-merge-commit' = 'pre-merge-commit'
        'post-commit'      = 'post-commit'
    }
    $first = @{}
    foreach ($hookName in @('pre-commit', 'pre-merge-commit', 'post-commit')) {
        $hookPath = Join-Path $hooksDir $hookName
        Assert-True (Test-Path -LiteralPath $hookPath -PathType Leaf) "installed hook exists: $hookName"
        $text = [System.IO.File]::ReadAllText($hookPath)
        $first[$hookName] = $text
        Assert-Equal 1 ([regex]::Matches($text, [regex]::Escape($markerBegin)).Count) "$hookName has one managed begin marker"
        Assert-Equal 1 ([regex]::Matches($text, [regex]::Escape($markerEnd)).Count) "$hookName has one managed end marker"
        Assert-True ($text.Contains('pwsh -NoProfile -File')) "$hookName invokes pwsh -NoProfile -File"
        Assert-True ($text.Contains("-Hook $($expectedModes[$hookName])")) "$hookName passes expected -Hook mode"
        Assert-True (-not ($text -match '(?i)ExecutionPolicy')) "$hookName does not use an ExecutionPolicy override"
        Assert-True ($text.StartsWith('#!/bin/sh')) "$hookName starts with /bin/sh shebang"
        Assert-True (-not $text.Contains("`r")) "$hookName uses LF line endings"
    }

    Assert-True ($first['pre-commit'].Contains('echo user-pre-commit')) 'pre-commit preserves user content'
    $blockIndex = $first['pre-commit'].IndexOf($markerBegin)
    $exitIndex = $first['pre-commit'].LastIndexOf('exit 0')
    Assert-True ($blockIndex -gt 0 -and $exitIndex -gt $blockIndex) 'managed pre-commit block is inserted before trailing user exit 0'
    Assert-True ($first['post-commit'].Contains('echo user-post-commit')) 'post-commit preserves user content'
    Assert-Equal $unrelated ([System.IO.File]::ReadAllText((Join-Path $hooksDir 'pre-push'))) 'unrelated hook is untouched'

    Install-TestHooks -Repo $repo -PassRepoRoot
    foreach ($hookName in @('pre-commit', 'pre-merge-commit', 'post-commit')) {
        Assert-Equal $first[$hookName] ([System.IO.File]::ReadAllText((Join-Path $hooksDir $hookName))) "reinstall is idempotent for $hookName"
    }

    $nonSampleHooks = @(Get-ChildItem -LiteralPath $hooksDir -File | Where-Object { $_.Name -notlike '*.sample' } | ForEach-Object { $_.Name } | Sort-Object)
    Assert-LinesEqual -Expected @('post-commit', 'pre-commit', 'pre-merge-commit', 'pre-push') -Actual $nonSampleHooks -Message 'installer only adds the three managed hooks'

    # First commit (no HEAD): an explicitly introduced version must not be bumped.
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '-A')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'baseline')
    Assert-Equal '0.3.0' (Get-HeadVersion -Repo $repo) 'initial commit preserves introduced version'
    Assert-Equal '0.3.0' (Get-WorktreeVersion -Repo $repo) 'initial commit leaves worktree version unchanged'

    $logPath = Join-Path $repo 'user-hook.log'
    Assert-True (Test-Path -LiteralPath $logPath -PathType Leaf) 'user hook log exists after initial commit'
    $initialLog = [System.IO.File]::ReadAllText($logPath)
    Assert-True ($initialLog -match 'user-pre-commit') 'user pre-commit hook content still runs'
    Assert-True ($initialLog -match 'user-post-commit') 'user post-commit hook content still runs'

    Set-RepoFile $repo 'src/App.cs' "class App { int V => 1; }`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/App.cs')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'source change')
    Assert-Equal '0.3.1' (Get-HeadVersion -Repo $repo) 'source commit bumps patch through installed hooks'
    Assert-Equal '0.3.1' (Get-WorktreeVersion -Repo $repo) 'source commit updates worktree version'
    $laterLog = [System.IO.File]::ReadAllText($logPath)
    Assert-True (([regex]::Matches($laterLog, 'user-pre-commit')).Count -ge 2) 'user pre-commit runs before managed block on later commits'
}

function Test-SourcePathsBumpPatch {
    $repo = New-BaselineRepo -Name 'source-paths'
    $cases = @(
        @{ Path = 'src/App.cs'; Content = "class App { int V => 1; }`n" },
        @{ Path = 'tests/AppTests.cs'; Content = "class AppTests { int V => 1; }`n" },
        @{ Path = 'build/extra.props'; Content = "<Project />`n" },
        @{ Path = 'Starry.sln'; Content = "Microsoft Visual Studio Solution File, Format Version 12.00`n# Visual Studio Version 18`n" },
        @{ Path = 'global.json'; Content = '{"sdk":{"version":"11.0.100"}}' + "`n" },
        @{ Path = 'Directory.Build.props'; Content = "<Project />`n" },
        @{ Path = 'Directory.Build.targets'; Content = "<Project />`n" },
        @{ Path = 'Directory.Packages.props'; Content = "<Project />`n" }
    )

    $expectedPatch = 0
    foreach ($case in $cases) {
        Set-RepoFile $repo $case.Path $case.Content
        $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', $case.Path)
        $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', "touch $($case.Path)")
        $expectedPatch++
        $expected = "0.3.$expectedPatch"
        Assert-Equal $expected (Get-HeadVersion -Repo $repo) "HEAD version after staging $($case.Path)"
        Assert-Equal $expected (Get-WorktreeVersion -Repo $repo) "worktree version after staging $($case.Path)"
        Assert-Equal '' (Invoke-Git -Repo $repo -GitArgs @('status', '--porcelain=v1')) "clean status after staging $($case.Path)"
        $propsText = Get-HeadFileText -Repo $repo -RelativePath 'build/Version.props'
        Assert-True ($propsText.Contains('<Version Condition=')) "Version element attributes preserved after $($case.Path)"
        Assert-True ($propsText.Contains('<IncludeSourceRevisionInInformationalVersion>true</IncludeSourceRevisionInInformationalVersion>')) "sibling properties preserved after $($case.Path)"
    }
}

function Test-NonSourcePathsDoNotBump {
    $repo = New-BaselineRepo -Name 'non-source-paths'
    Set-RepoFile $repo 'docs/note.md' "docs edit`n"
    Set-RepoFile $repo 'benchmarks/bench.txt' "bench edit`n"
    Set-RepoFile $repo 'README.md' "readme edit`n"
    Set-RepoFile $repo 'eng/tool.ps1' "Write-Output 'tool edit'`n"
    Set-RepoFile $repo 'scripts/ci/tool.ps1' "Write-Output 'ci edit'`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '-A')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'docs benchmarks and tooling only')

    Assert-Equal '0.3.0' (Get-HeadVersion -Repo $repo) 'docs/benchmarks/tooling-only commit must not bump'
    Assert-Equal '0.3.0' (Get-WorktreeVersion -Repo $repo) 'worktree version unchanged for non-source commit'
    $changed = Invoke-Git -Repo $repo -GitArgs @('diff-tree', '--no-commit-id', '--name-only', '-r', 'HEAD')
    Assert-True (-not ((Get-OutputLines -Text $changed) -contains 'build/Version.props')) 'Version.props is not included in non-source commit'

    # A mixed commit that includes src/ must bump.
    Set-RepoFile $repo 'docs/note.md' "mixed docs`n"
    Set-RepoFile $repo 'src/App.cs' "class App { int V => 7; }`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'docs/note.md', 'src/App.cs')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'mixed change')
    Assert-Equal '0.3.1' (Get-HeadVersion -Repo $repo) 'mixed docs+src commit bumps patch'
    Assert-Equal '0.3.1' (Get-WorktreeVersion -Repo $repo) 'worktree reflects mixed bump'
}

function Test-ManualVersionChangePreserved {
    $repo = New-BaselineRepo -Name 'manual-version'
    Set-RepoFile $repo 'build/Version.props' (Get-VersionPropsText -Version '0.4.0')
    Set-RepoFile $repo 'src/App.cs' "class App { int V => 2; }`n"
    Set-RepoFile $repo 'docs/note.md' "unstaged docs edit`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'build/Version.props', 'src/App.cs')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'manual minor release')

    Assert-Equal '0.4.0' (Get-HeadVersion -Repo $repo) 'manual version change is preserved'
    Assert-Equal '0.4.0' (Get-WorktreeVersion -Repo $repo) 'worktree keeps manual version'
    $statusLines = @(Get-StatusLines -Repo $repo)
    Assert-LinesEqual -Expected @(' M docs/note.md') -Actual $statusLines -Message 'unrelated unstaged change preserved after manual release commit'

    Set-RepoFile $repo 'src/App.cs' "class App { int V => 3; }`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/App.cs')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'source after release')
    Assert-Equal '0.4.1' (Get-HeadVersion -Repo $repo) 'subsequent source commit bumps patch from manual version'
    Assert-Equal '0.4.1' (Get-WorktreeVersion -Repo $repo) 'worktree version bumped after release'
    Assert-LinesEqual -Expected @(' M docs/note.md') -Actual @(Get-StatusLines -Repo $repo) -Message 'unstaged change still preserved after bump commit'
}

function Test-PrereleaseVersionPreserved {
    $repo = New-BaselineRepo -Name 'prerelease'
    Set-RepoFile $repo 'build/Version.props' (Get-VersionPropsText -Version '0.4.0-rc.1')
    Set-RepoFile $repo 'src/App.cs' "class App { int V => 4; }`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '-A')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'start prerelease')

    Assert-Equal '0.4.0-rc.1' (Get-HeadVersion -Repo $repo) 'pre-release version is not bumped'
    Assert-Equal '0.4.0-rc.1' (Get-WorktreeVersion -Repo $repo) 'worktree keeps pre-release version'

    Set-RepoFile $repo 'src/App.cs' "class App { int V => 5; }`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/App.cs')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'source during prerelease')

    Assert-Equal '0.4.0-rc.1' (Get-HeadVersion -Repo $repo) 'commit on pre-release keeps suffix untouched'
    Assert-Equal '0.4.0-rc.1' (Get-WorktreeVersion -Repo $repo) 'worktree pre-release untouched'
    Assert-Equal '' (Invoke-Git -Repo $repo -GitArgs @('status', '--porcelain=v1')) 'clean status after prerelease commits'
}

function Test-EmptyCommitDoesNotBump {
    $repo = New-BaselineRepo -Name 'empty-commit'
    $before = (Invoke-Git -Repo $repo -GitArgs @('rev-list', '--count', 'HEAD')).Trim()
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '--allow-empty', '-q', '-m', 'empty commit')
    $after = (Invoke-Git -Repo $repo -GitArgs @('rev-list', '--count', 'HEAD')).Trim()
    Assert-Equal ([string]([int]$before + 1)) $after 'empty commit was created'
    Assert-Equal '0.3.0' (Get-HeadVersion -Repo $repo) 'empty commit does not bump version'
    Assert-Equal '0.3.0' (Get-WorktreeVersion -Repo $repo) 'empty commit leaves worktree version unchanged'
    Assert-Equal '' (Invoke-Git -Repo $repo -GitArgs @('status', '--porcelain=v1')) 'empty commit leaves clean status'
}

function Test-SkipEnvSkipsBump {
    $repo = New-BaselineRepo -Name 'skip-env'
    Set-RepoFile $repo 'src/App.cs' "class App { int V => 8; }`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/App.cs')
    $null = Invoke-GitWithSkipEnv -Repo $repo -Message 'skip version bump'

    Assert-Equal '0.3.0' (Get-HeadVersion -Repo $repo) 'STARRY_SKIP_VERSION_BUMP=1 skips bump'
    Assert-Equal '0.3.0' (Get-WorktreeVersion -Repo $repo) 'skip keeps worktree version unchanged'
    Assert-Equal '' (Invoke-Git -Repo $repo -GitArgs @('status', '--porcelain=v1')) 'skip leaves clean status'

    Set-RepoFile $repo 'src/App.cs' "class App { int V => 9; }`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/App.cs')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'normal after skip')
    Assert-Equal '0.3.1' (Get-HeadVersion -Repo $repo) 'bumping resumes after skip env is cleared'
    Assert-Equal '0.3.1' (Get-WorktreeVersion -Repo $repo) 'worktree bumps after skip env is cleared'
}

function Test-UnstagedVersionEditPreserved {
    $repo = New-BaselineRepo -Name 'unstaged-version'
    $manualText = Get-VersionPropsText -Version '0.3.9'
    Set-RepoFile $repo 'build/Version.props' $manualText
    Set-RepoFile $repo 'src/App.cs' "class App { int V => 10; }`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/App.cs')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'source with unstaged manual version')

    Assert-Equal '0.3.1' (Get-HeadVersion -Repo $repo) 'commit bumps staged/HEAD version, not unstaged edit'
    Assert-Equal '0.3.9' (Get-WorktreeVersion -Repo $repo) 'unstaged manual Version.props edit is preserved'
    Assert-Equal $manualText ([System.IO.File]::ReadAllText((Join-Path $repo 'build\Version.props'))) 'unstaged Version.props content is byte-for-byte preserved'
    Assert-Equal '0.3.1' (Get-IndexVersion -Repo $repo) 'index holds the committed bumped version'
    Assert-Equal '' (Invoke-Git -Repo $repo -GitArgs @('diff', '--cached', '--name-only')) 'no staged changes remain'
    Assert-LinesEqual -Expected @('build/Version.props') -Actual @(Get-OutputLines -Text (Invoke-Git -Repo $repo -GitArgs @('diff', '--name-only'))) -Message 'unstaged diff is only Version.props'
    Assert-LinesEqual -Expected @(' M build/Version.props') -Actual @(Get-StatusLines -Repo $repo) -Message 'status shows only unstaged Version.props edit'
}

function Test-CommitOnlyRealIndexSync {
    $repo = New-BaselineRepo -Name 'commit-only'
    Set-RepoFile $repo 'src/App.cs' "class App { int Only => 1; }`n"
    Set-RepoFile $repo 'src/Other.cs' "class Other { int Staged => 1; }`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/Other.cs')
    Set-RepoFile $repo 'docs/note.md' "unstaged note edit`n"

    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '--only', '-m', 'only App.cs', '--', 'src/App.cs')

    Assert-Equal '0.3.1' (Get-HeadVersion -Repo $repo) '--only commit bumps Version.props'
    Assert-Equal '0.3.1' (Get-WorktreeVersion -Repo $repo) '--only commit updates worktree version'
    Assert-Equal '0.3.1' (Get-IndexVersion -Repo $repo) 'real index Version.props is synced to HEAD'
    Assert-True ((Get-HeadFileText -Repo $repo -RelativePath 'src/App.cs').Contains('Only => 1')) '--only commits App.cs change'
    $excluded = Invoke-GitCapture -Repo $repo -GitArgs @('cat-file', '-e', 'HEAD:src/Other.cs')
    Assert-True ($excluded.ExitCode -ne 0) 'unrelated staged file is not included in --only commit'

    $stagedNames = @(Get-OutputLines -Text (Invoke-Git -Repo $repo -GitArgs @('diff', '--cached', '--name-only')))
    Assert-LinesEqual -Expected @('src/Other.cs') -Actual $stagedNames -Message 'real index keeps unrelated staged change only'
    Assert-Equal 'class Other { int Staged => 1; }' ((Invoke-Git -Repo $repo -GitArgs @('show', ':src/Other.cs')).Trim()) 'staged Other.cs content preserved'

    $unstagedNames = @(Get-OutputLines -Text (Invoke-Git -Repo $repo -GitArgs @('diff', '--name-only')))
    Assert-LinesEqual -Expected @('docs/note.md') -Actual $unstagedNames -Message 'unstaged worktree change preserved'
    Assert-LinesEqual -Expected @('A  src/Other.cs', ' M docs/note.md') -Actual @(Get-StatusLines -Repo $repo) -Message 'status after --only keeps other staged and unstaged changes'
}

function Test-CommitOnlyPreservesStagedManualVersion {
    $repo = New-BaselineRepo -Name 'commit-only-staged-version'
    Set-RepoFile $repo 'src/App.cs' "class App { int Only => 2; }`n"
    $manualText = Get-VersionPropsText -Version '0.3.9'
    Set-RepoFile $repo 'build/Version.props' $manualText
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'build/Version.props')
    Set-RepoFile $repo 'docs/note.md' "unstaged note`n"

    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '--only', '-m', 'only App.cs', '--', 'src/App.cs')

    Assert-Equal '0.3.1' (Get-HeadVersion -Repo $repo) '--only commit bumps from HEAD version'
    Assert-Equal '0.3.9' (Get-WorktreeVersion -Repo $repo) 'staged manual Version.props worktree edit preserved'
    Assert-Equal '0.3.9' (Get-IndexVersion -Repo $repo) 'staged manual Version.props remains staged'
    Assert-Equal $manualText ([System.IO.File]::ReadAllText((Join-Path $repo 'build\Version.props'))) 'manual Version.props content preserved under --only'

    $stagedNames = @(Get-OutputLines -Text (Invoke-Git -Repo $repo -GitArgs @('diff', '--cached', '--name-only')))
    Assert-LinesEqual -Expected @('build/Version.props') -Actual $stagedNames -Message 'staged manual Version.props remains in real index'
    $unstagedNames = @(Get-OutputLines -Text (Invoke-Git -Repo $repo -GitArgs @('diff', '--name-only')))
    Assert-LinesEqual -Expected @('docs/note.md') -Actual $unstagedNames -Message 'unstaged docs change preserved with staged manual version'
}

function Test-CommitOnlyPreservesUnstagedManualVersion {
    $repo = New-BaselineRepo -Name 'commit-only-unstaged-version'
    Set-RepoFile $repo 'src/App.cs' "class App { int Only => 3; }`n"
    $manualText = Get-VersionPropsText -Version '0.3.9'
    Set-RepoFile $repo 'build/Version.props' $manualText

    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '--only', '-m', 'only App.cs', '--', 'src/App.cs')

    Assert-Equal '0.3.1' (Get-HeadVersion -Repo $repo) '--only commit bumps HEAD version'
    Assert-Equal '0.3.1' (Get-IndexVersion -Repo $repo) 'real index advanced to bumped HEAD blob'
    Assert-Equal '0.3.9' (Get-WorktreeVersion -Repo $repo) 'unstaged manual Version.props edit preserved under --only'
    Assert-Equal $manualText ([System.IO.File]::ReadAllText((Join-Path $repo 'build\Version.props'))) 'unstaged manual Version.props content preserved under --only'
    Assert-Equal '' (Invoke-Git -Repo $repo -GitArgs @('diff', '--cached', '--name-only')) 'no staged changes after --only'
    Assert-LinesEqual -Expected @(' M build/Version.props') -Actual @(Get-StatusLines -Repo $repo) -Message 'status shows only unstaged manual Version.props'
}

function Test-UserHookRejectionAbortsWithoutBump {
    $repo = New-RawRepo -Name 'user-hook-reject'
    Set-RepoFile $repo 'build/Version.props' (Get-VersionPropsText -Version '0.3.0')
    Set-RepoFile $repo 'src/App.cs' "class App { int V => 0; }`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '-A')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'baseline')

    $hookPath = Join-Path $repo '.git\hooks\pre-commit'
    $userHook = @(
        '#!/bin/sh',
        'echo user-reject >&2',
        'exit 1'
    ) -join "`n"
    [System.IO.File]::WriteAllText($hookPath, $userHook + "`n", [System.Text.UTF8Encoding]::new($false))
    Install-TestHooks -Repo $repo
    Assert-True ([System.IO.File]::ReadAllText($hookPath).Contains('user-reject')) 'install preserved rejecting user hook'

    Set-RepoFile $repo 'src/App.cs' "class App { int V => 1; }`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/App.cs')
    $result = Invoke-GitCapture -Repo $repo -GitArgs @('commit', '-q', '-m', 'must be rejected')
    Assert-True ($result.ExitCode -ne 0) 'rejecting user pre-commit hook aborts commit'
    Assert-Equal '0.3.0' (Get-HeadVersion -Repo $repo) 'aborted commit does not bump HEAD version'
    Assert-Equal '0.3.0' (Get-WorktreeVersion -Repo $repo) 'aborted commit leaves worktree version unchanged'
    Assert-Equal '0.3.0' (Get-IndexVersion -Repo $repo) 'aborted commit leaves index version unchanged'
    Assert-LinesEqual -Expected @('M  src/App.cs') -Actual @(Get-StatusLines -Repo $repo) -Message 'staged change remains staged after user hook rejection'
}

function Test-MarkerGuardsDirect {
    $repo = New-BaselineRepo -Name 'marker-guards'
    $gitDir = (Invoke-Git -Repo $repo -GitArgs @('rev-parse', '--absolute-git-dir')).Trim()
    $headSha = (Invoke-Git -Repo $repo -GitArgs @('rev-parse', 'HEAD')).Trim()

    # Positive control: direct script invocation bumps when no marker exists.
    Set-RepoFile $repo 'src/App.cs' "class App { int V => 11; }`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/App.cs')
    Invoke-BumpScriptAt -Repo $repo -Hook 'pre-commit'
    Assert-Equal '0.3.1' (Get-IndexVersion -Repo $repo) 'direct bump updates index version'
    Assert-Equal '0.3.1' (Get-WorktreeVersion -Repo $repo) 'direct bump updates worktree version'

    foreach ($marker in @('rebase-merge', 'rebase-apply', 'CHERRY_PICK_HEAD', 'REVERT_HEAD', 'MERGE_HEAD')) {
        # HEAD is still the un-bumped baseline commit; reset discards the positive-control bump.
        $null = Invoke-Git -Repo $repo -GitArgs @('reset', '--hard', '-q', 'HEAD')
        Assert-Equal '0.3.0' (Get-WorktreeVersion -Repo $repo) 'repo reset to baseline before marker guard test'

        $markerPath = Join-Path $gitDir $marker
        if ($marker -in @('rebase-merge', 'rebase-apply')) {
            New-Item -ItemType Directory -Force -Path $markerPath | Out-Null
        } else {
            [System.IO.File]::WriteAllText($markerPath, $headSha + "`n", [System.Text.UTF8Encoding]::new($false))
        }
        try {
            Set-RepoFile $repo 'src/App.cs' "class App { int Marker => 1; } // $marker`n"
            $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/App.cs')
            Invoke-BumpScriptAt -Repo $repo -Hook 'pre-commit'
            Assert-Equal '0.3.0' (Get-IndexVersion -Repo $repo) "index version stays unchanged for $marker"
            Assert-Equal '0.3.0' (Get-WorktreeVersion -Repo $repo) "worktree version stays unchanged for $marker"
        } finally {
            if (Test-Path -LiteralPath $markerPath) { Remove-Item -LiteralPath $markerPath -Recurse -Force }
        }
    }
}

function Test-CherryPickDoesNotBump {
    $repo = New-BaselineRepo -Name 'cherry-pick'
    $null = Invoke-Git -Repo $repo -GitArgs @('checkout', '-q', '-b', 'feature')
    Set-RepoFile $repo 'src/Feature.cs' "class Feature {}`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/Feature.cs')
    $null = Invoke-GitWithSkipEnv -Repo $repo -Message 'feature commit without bump'
    Assert-Equal '0.3.0' (Get-HeadVersion -Repo $repo) 'feature commit skipped bump as arranged'

    $null = Invoke-Git -Repo $repo -GitArgs @('checkout', '-q', 'main')
    $null = Invoke-Git -Repo $repo -GitArgs @('cherry-pick', 'feature')
    Assert-Equal '0.3.0' (Get-HeadVersion -Repo $repo) 'cherry-pick does not bump patch'
    Assert-Equal '0.3.0' (Get-WorktreeVersion -Repo $repo) 'cherry-pick leaves worktree version unchanged'
    Assert-True ((Get-HeadFileText -Repo $repo -RelativePath 'src/Feature.cs').Contains('Feature')) 'cherry-pick committed feature file'
    Assert-Equal '' (Invoke-Git -Repo $repo -GitArgs @('status', '--porcelain=v1')) 'cherry-pick leaves clean status'
}

function Test-RevertDoesNotBump {
    $repo = New-BaselineRepo -Name 'revert'
    Set-RepoFile $repo 'src/Feature.cs' "class Feature {}`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/Feature.cs')
    $null = Invoke-GitWithSkipEnv -Repo $repo -Message 'add feature without bump'
    Assert-Equal '0.3.0' (Get-HeadVersion -Repo $repo) 'feature commit skipped bump as arranged'

    $null = Invoke-Git -Repo $repo -GitArgs @('revert', '--no-edit', 'HEAD')
    Assert-Equal '0.3.0' (Get-HeadVersion -Repo $repo) 'revert does not bump patch'
    Assert-Equal '0.3.0' (Get-WorktreeVersion -Repo $repo) 'revert leaves worktree version unchanged'
    $removed = Invoke-GitCapture -Repo $repo -GitArgs @('cat-file', '-e', 'HEAD:src/Feature.cs')
    Assert-True ($removed.ExitCode -ne 0) 'revert removed feature file from HEAD'
    Assert-Equal '' (Invoke-Git -Repo $repo -GitArgs @('status', '--porcelain=v1')) 'revert leaves clean status'
}

function Test-RebaseDoesNotBump {
    $repo = New-BaselineRepo -Name 'rebase'
    $null = Invoke-Git -Repo $repo -GitArgs @('checkout', '-q', '-b', 'feature')
    Set-RepoFile $repo 'src/Feature.cs' "class Feature {}`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/Feature.cs')
    $null = Invoke-GitWithSkipEnv -Repo $repo -Message 'feature commit without bump'

    $null = Invoke-Git -Repo $repo -GitArgs @('checkout', '-q', 'main')
    Set-RepoFile $repo 'docs/note.md' "main docs edit`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'docs/note.md')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'docs on main')
    Assert-Equal '0.3.0' (Get-HeadVersion -Repo $repo) 'docs commit on main did not bump'

    $null = Invoke-Git -Repo $repo -GitArgs @('checkout', '-q', 'feature')
    $null = Invoke-Git -Repo $repo -GitArgs @('rebase', 'main')
    Assert-Equal '0.3.0' (Get-HeadVersion -Repo $repo) 'rebased commit does not bump patch'
    Assert-Equal '0.3.0' (Get-WorktreeVersion -Repo $repo) 'rebase leaves worktree version unchanged'
    Assert-True ((Get-HeadFileText -Repo $repo -RelativePath 'src/Feature.cs').Contains('Feature')) 'rebased commit still contains feature file'
    Assert-True ((Get-HeadFileText -Repo $repo -RelativePath 'docs/note.md').Contains('main docs edit')) 'rebased commit sits on updated main'
    Assert-Equal '' (Invoke-Git -Repo $repo -GitArgs @('status', '--porcelain=v1')) 'rebase leaves clean status'
}

function Test-MergeVersionHooks {
    $repo = New-BaselineRepo -Name 'merge'

    # Merge commits must stay clean: Git's merge path captures the tree before
    # pre-merge-commit index edits take effect, so the hook deliberately skips
    # bumping and simply preserves the version produced on the branch.
    $null = Invoke-Git -Repo $repo -GitArgs @('checkout', '-q', '-b', 'feature-source')
    Set-RepoFile $repo 'src/Feature.cs' "class Feature {}`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/Feature.cs')
    $null = Invoke-GitWithSkipEnv -Repo $repo -Message 'feature source without bump'

    $null = Invoke-Git -Repo $repo -GitArgs @('checkout', '-q', 'main')
    $null = Invoke-Git -Repo $repo -GitArgs @('merge', '--no-ff', '--no-edit', 'feature-source')
    Assert-Equal '0.3.0' (Get-HeadVersion -Repo $repo) 'merge keeps branch version when branch skipped bump'
    Assert-Equal '0.3.0' (Get-WorktreeVersion -Repo $repo) 'merge leaves worktree version consistent with HEAD'
    $parents = @(Get-OutputLines -Text (Invoke-Git -Repo $repo -GitArgs @('rev-list', '--parents', '-n', '1', 'HEAD')))
    $parentCount = ($parents[0] -split '\s+').Count - 1
    Assert-Equal 2 $parentCount 'source merge produced a two-parent merge commit'
    Assert-Equal '' (Invoke-Git -Repo $repo -GitArgs @('status', '--porcelain=v1')) 'merge leaves clean status without dirty Version.props'

    # Normal workflow: branch commit bumps patch, merge carries the bumped version.
    $null = Invoke-Git -Repo $repo -GitArgs @('checkout', '-q', '-b', 'feature-bumped')
    Set-RepoFile $repo 'src/Feature2.cs' "class Feature2 {}`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'src/Feature2.cs')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'feature branch bump')
    Assert-Equal '0.3.1' (Get-HeadVersion -Repo $repo) 'feature branch commit bumps to 0.3.1'

    $null = Invoke-Git -Repo $repo -GitArgs @('checkout', '-q', 'main')
    $null = Invoke-Git -Repo $repo -GitArgs @('merge', '--no-ff', '--no-edit', 'feature-bumped')
    Assert-Equal '0.3.1' (Get-HeadVersion -Repo $repo) 'merge preserves bumped branch version without extra bump'
    Assert-Equal '0.3.1' (Get-WorktreeVersion -Repo $repo) 'worktree reflects preserved branch version'
    Assert-Equal '' (Invoke-Git -Repo $repo -GitArgs @('status', '--porcelain=v1')) 'bumped-version merge leaves clean status'

    # Docs-only branch keeps version and merge does not bump.
    $null = Invoke-Git -Repo $repo -GitArgs @('checkout', '-q', '-b', 'docs-branch')
    Set-RepoFile $repo 'docs/note.md' "docs merge edit`n"
    $null = Invoke-Git -Repo $repo -GitArgs @('add', '--', 'docs/note.md')
    $null = Invoke-Git -Repo $repo -GitArgs @('commit', '-q', '-m', 'docs branch change')
    Assert-Equal '0.3.1' (Get-HeadVersion -Repo $repo) 'docs branch commit did not bump'

    $null = Invoke-Git -Repo $repo -GitArgs @('checkout', '-q', 'main')
    $null = Invoke-Git -Repo $repo -GitArgs @('merge', '--no-ff', '--no-edit', 'docs-branch')
    Assert-Equal '0.3.1' (Get-HeadVersion -Repo $repo) 'docs-only merge does not bump patch'
    Assert-Equal '0.3.1' (Get-WorktreeVersion -Repo $repo) 'docs-only merge leaves worktree version unchanged'
    Assert-Equal '' (Invoke-Git -Repo $repo -GitArgs @('status', '--porcelain=v1')) 'docs-only merge leaves clean status'
}

$tests = @(
    @{ Name = 'install hooks idempotent, repo-local, preserves user hooks'; Body = { Test-InstallHooksPreservesUserHooksAndIsIdempotent } },
    @{ Name = 'build-relevant staged paths bump patch'; Body = { Test-SourcePathsBumpPatch } },
    @{ Name = 'docs/benchmarks/tooling-only changes do not bump'; Body = { Test-NonSourcePathsDoNotBump } },
    @{ Name = 'manual version changes are preserved'; Body = { Test-ManualVersionChangePreserved } },
    @{ Name = 'pre-release versions are preserved'; Body = { Test-PrereleaseVersionPreserved } },
    @{ Name = 'empty commits do not bump'; Body = { Test-EmptyCommitDoesNotBump } },
    @{ Name = 'STARRY_SKIP_VERSION_BUMP=1 skips bump'; Body = { Test-SkipEnvSkipsBump } },
    @{ Name = 'unstaged Version.props edit is preserved'; Body = { Test-UnstagedVersionEditPreserved } },
    @{ Name = 'git commit --only syncs real index and preserves other changes'; Body = { Test-CommitOnlyRealIndexSync } },
    @{ Name = 'git commit --only preserves staged manual Version.props'; Body = { Test-CommitOnlyPreservesStagedManualVersion } },
    @{ Name = 'git commit --only preserves unstaged manual Version.props'; Body = { Test-CommitOnlyPreservesUnstagedManualVersion } },
    @{ Name = 'rejecting user pre-commit hook aborts without bump'; Body = { Test-UserHookRejectionAbortsWithoutBump } },
    @{ Name = 'rebase/cherry-pick/revert markers skip direct bump'; Body = { Test-MarkerGuardsDirect } },
    @{ Name = 'real cherry-pick does not bump'; Body = { Test-CherryPickDoesNotBump } },
    @{ Name = 'real revert does not bump'; Body = { Test-RevertDoesNotBump } },
    @{ Name = 'real rebase does not bump'; Body = { Test-RebaseDoesNotBump } },
    @{ Name = 'merge commits stay clean and preserve branch version'; Body = { Test-MergeVersionHooks } }
)

$failed = 0
$passed = 0
try {
    New-Item -ItemType Directory -Force -Path $script:TestRoot | Out-Null
    $emptyConfig = Join-Path $script:TestRoot 'empty.gitconfig'
    [System.IO.File]::WriteAllText($emptyConfig, '', [System.Text.UTF8Encoding]::new($false))

    Set-ProcessEnv -Name 'GIT_CONFIG_GLOBAL' -Value $emptyConfig
    Set-ProcessEnv -Name 'GIT_CONFIG_NOSYSTEM' -Value '1'
    Set-ProcessEnv -Name 'GIT_DIR' -Value $null
    Set-ProcessEnv -Name 'GIT_WORK_TREE' -Value $null
    Set-ProcessEnv -Name 'GIT_INDEX_FILE' -Value $null
    Set-ProcessEnv -Name 'STARRY_SKIP_VERSION_BUMP' -Value $null

    foreach ($test in $tests) {
        try {
            $null = & $test.Body
            $passed++
            Write-Host "[PASS] $($test.Name)"
        } catch {
            $failed++
            Write-Host "[FAIL] $($test.Name)"
            Write-Host "       $($_.Exception.Message)"
        }
    }
} catch {
    $failed++
    Write-Host "[FAIL] test harness setup"
    Write-Host "       $($_.Exception.Message)"
} finally {
    foreach ($name in $envNamesToRestore) {
        Set-ProcessEnv -Name $name -Value $savedEnv[$name]
    }
    if (Test-Path -LiteralPath $script:TestRoot) {
        Remove-Item -LiteralPath $script:TestRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host ("Summary: {0} passed, {1} failed" -f $passed, $failed)
if ($failed -gt 0) { exit 1 }
exit 0

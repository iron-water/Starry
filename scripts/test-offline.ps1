<#
.SYNOPSIS
    Starry 一键离线验证脚本（对标 FuFuCode：代码/架构/测试回归独立于人工文档巡检）。

.PARAMETER SkipAnalyze
    跳过 flutter analyze（快速迭代时使用；最终验收勿跳过）。

.PARAMETER SkipFlutterTest
    跳过 flutter test（仅跑架构守卫 + domain 单测 + analyze）。
#>
[CmdletBinding()]
param(
    [switch]$SkipAnalyze,
    [switch]$SkipFlutterTest
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$flutter = if (Test-Path 'C:\dev\flutter\bin\flutter.bat') { 'C:\dev\flutter\bin\flutter.bat' } else { 'flutter' }
$dart = if (Test-Path 'C:\dev\flutter\bin\dart.bat') { 'C:\dev\flutter\bin\dart.bat' } else { 'dart' }

if (-not $env:PUB_HOSTED_URL) { $env:PUB_HOSTED_URL = 'https://pub.flutter-io.cn' }
if (-not $env:FLUTTER_STORAGE_BASE_URL) { $env:FLUTTER_STORAGE_BASE_URL = 'https://storage.flutter-io.cn' }

function Invoke-Step {
    param([string]$Title, [scriptblock]$Body)
    Write-Host "`n=== $Title ===" -ForegroundColor Cyan
    & $Body
    if ($LASTEXITCODE -ne 0) {
        throw "Step failed ($LASTEXITCODE): $Title"
    }
}

Invoke-Step 'Architecture guard (MIT Axiomatic Design lower-triangle)' {
    pwsh -NoProfile -File (Join-Path $root 'scripts\check-architecture.ps1') -Root $root
}

Invoke-Step 'Seed integrity check (validate_seed.py)' {
    Push-Location (Join-Path $root 'packages\starry_domain')
    try { & python (Join-Path $root 'tools\validate_seed.py') } finally { Pop-Location }
}

Invoke-Step 'packages/starry_domain dart analyze & test' {
    Push-Location (Join-Path $root 'packages\starry_domain')
    try {
        & $dart analyze
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        & $dart test
    } finally { Pop-Location }
}

if (-not $SkipAnalyze) {
    Invoke-Step 'app flutter analyze' {
        Push-Location (Join-Path $root 'app')
        try { & $flutter analyze --no-pub } finally { Pop-Location }
    }
}

if (-not $SkipFlutterTest) {
    Invoke-Step 'app flutter test --no-pub' {
        Push-Location (Join-Path $root 'app')
        try { & $flutter test --no-pub --reporter compact } finally { Pop-Location }
    }
}

Write-Host "`nALL OFFLINE CHECKS PASSED." -ForegroundColor Green

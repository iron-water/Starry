#requires -Version 7.0
[CmdletBinding()]
param([string]$Feed = 'artifacts')

$ErrorActionPreference = 'Stop'
$feedPath = (Resolve-Path -LiteralPath $Feed).Path
$version = & (Join-Path $PSScriptRoot '../version.ps1')
$work = [IO.Directory]::CreateTempSubdirectory('starry-package-test-')
$previous = $env:NUGET_PACKAGES
try {
    # A clean cache and this feed alone prevent unrelated packages with similar names from satisfying the test.
    $env:NUGET_PACKAGES = Join-Path $work.FullName 'cache'
    $project = Join-Path $work.FullName 'Consumer.csproj'
    @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <NuGetAudit>false</NuGetAudit>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath $project -Encoding utf8NoBOM
    @'
using Starry;
using Starry.Store;

var core = typeof(Trees).Assembly.GetName().Name;
var store = typeof(SnapshotStore).Assembly.GetName().Name;
if (core != "Starry" || store != "Starry.Store") throw new System.Exception("Unexpected assembly names");
System.Console.WriteLine($"Loaded {core} and {store} through StarryLive.Store");
'@ | Set-Content -LiteralPath (Join-Path $work.FullName 'Program.cs') -Encoding utf8NoBOM

    dotnet package add StarryLive.Store --version $version --source $feedPath --project $project
    if ($LASTEXITCODE) { throw 'Failed to install StarryLive.Store from the package output.' }
    $assets = Get-Content -LiteralPath (Join-Path $work.FullName 'obj/project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
    $expected = @("StarryLive/$version", "StarryLive.Store/$version")
    if (Compare-Object $expected @($assets.libraries.Keys) -CaseSensitive) {
        throw "Unexpected package graph: $($assets.libraries.Keys -join ', ')"
    }
    dotnet run --project $project --no-restore -c Release
    if ($LASTEXITCODE) { throw 'Failed to run the consumer with the original namespaces.' }
}
finally {
    $env:NUGET_PACKAGES = $previous
    $work.Delete($true)
}

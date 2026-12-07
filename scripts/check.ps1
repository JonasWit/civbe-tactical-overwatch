<#
.SYNOPSIS
    Single verification command for CivBE Tactical Overwatch.
.DESCRIPTION
    Builds the .modinfo package and release ZIP archive, then executes the complete
    xUnit + MoonSharp automated test suite (pure Lua cores, BDD runtime boundary,
    manifest integrity, MD5 verification, localization completeness, and ZIP check).
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$buildScript = Join-Path $PSScriptRoot 'build-release.ps1'
$testProject = Join-Path $repoRoot 'tests\TacticalOverwatchTests\TacticalOverwatchTests.csproj'

& $buildScript

$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
if ($null -ne $dotnetCmd) {
    $dotnetExe = $dotnetCmd.Source
} elseif (Test-Path -LiteralPath 'C:\Program Files\dotnet\dotnet.exe') {
    $dotnetExe = 'C:\Program Files\dotnet\dotnet.exe'
} else {
    throw 'dotnet CLI not found on PATH or at C:\Program Files\dotnet\dotnet.exe'
}

& $dotnetExe test $testProject --verbosity minimal
exit $LASTEXITCODE

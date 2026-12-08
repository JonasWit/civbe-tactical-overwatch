<#
.SYNOPSIS
    Builds the official CivBE: Rising Tide .modinfo package and release ZIP archive.
.DESCRIPTION
    Stages mod/ files into dist/CivBE Tactical Overwatch (v 1)/, computes deterministic
    MD5 checksums, generates the CivBE .modinfo manifest, and creates a ready-to-extract
    release ZIP archive in dist/.
#>
[CmdletBinding()]
param(
    [string]$Version = '1.2.1',
    [int]$ModVersion = 5
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$modSrc = Join-Path $repoRoot 'mod'
$distDir = Join-Path $repoRoot 'dist'
$modFolderName = "CivBE Tactical Overwatch (v $ModVersion)"
$stagedDir = Join-Path $distDir $modFolderName
$modInfoPath = Join-Path $stagedDir "$modFolderName.modinfo"
$zipPath = Join-Path $distDir "CivBE-Tactical-Overwatch-v$Version.zip"

$modGuid = 'd4f7b8e2-9c41-4a3e-b812-7e3c5a91f402'
$risingTideDlcId = '54D2B257-C591-4045-8F17-A69F033166C7'

# Explicit deterministic manifest of mod files and their VFS import flags.
$manifestFiles = @(
    @{ Path = 'UI/InGame/TacticalStateStoreCore.lua'; Import = 1 },
    @{ Path = 'UI/InGame/TacticalStateStore.lua';     Import = 1 },
    @{ Path = 'UI/InGame/SentryOverwatchCore.lua';    Import = 1 },
    @{ Path = 'UI/InGame/SentryOverwatch.lua';        Import = 0 },
    @{ Path = 'UI/InGame/AutoHuntCore.lua';           Import = 1 },
    @{ Path = 'UI/InGame/AutoHunt.lua';               Import = 0 },
    @{ Path = 'UI/InGame/AutoBuildCore.lua';          Import = 1 },
    @{ Path = 'UI/InGame/AutoBuild.lua';              Import = 0 },
    @{ Path = 'UI/InGame/WorldView/UnitPanel.lua';    Import = 1 },
    @{ Path = 'UI/InGame/CityView/CityView.xml';      Import = 1 },
    @{ Path = 'UI/InGame/CityView/CityView.lua';      Import = 1 },
    @{ Path = 'Text/ModText_en_US.xml';               Import = 0 },
    @{ Path = 'Text/ModText_pl_PL.xml';               Import = 0 }
)

if (Test-Path -LiteralPath $stagedDir) {
    Remove-Item -LiteralPath $stagedDir -Recurse -Force
}
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
New-Item -ItemType Directory -Force -Path $stagedDir | Out-Null

$fileXmlLines = New-Object System.Collections.Generic.List[string]
foreach ($entry in $manifestFiles) {
    $relPath = $entry.Path
    $srcFile = Join-Path $modSrc ($relPath -replace '/', '\')
    if (-not (Test-Path -LiteralPath $srcFile)) {
        throw "Source mod file not found: $srcFile"
    }
    $dstFile = Join-Path $stagedDir ($relPath -replace '/', '\')
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dstFile) | Out-Null
    Copy-Item -LiteralPath $srcFile -Destination $dstFile -Force

    $md5 = (Get-FileHash -LiteralPath $dstFile -Algorithm MD5).Hash.ToUpperInvariant()
    $fileXmlLines.Add("    <File md5=`"$md5`" import=`"$($entry.Import)`">$relPath</File>")
}

$filesBlock = ($fileXmlLines -join "`r`n")
$modInfoXml = @"
<?xml version="1.0" encoding="utf-8"?>
<Mod id="$modGuid" version="$ModVersion">
  <Properties>
    <Name>CivBE Tactical Overwatch</Name>
    <Stability>Stable</Stability>
    <Teaser>Persistent Overwatch (Land/Naval/Air/Orbital), Autonomous Combat (Extermination &amp; War), and City Auto-Build Buildings.</Teaser>
    <Description>Adds persistent reactive Overwatch for Land/Naval ranged units (Alert), Air units (with survivability and interceptor checks, carrier-aware), and attacking Orbital satellites (including tiles directly beneath), two autonomous combat modes (Extermination with automatic Rising Tide nest pillaging, and Auto-Attack War with artillery setup and nearest-city retreat), and a per-city Auto-Build Buildings toggle (Advisor recommendations first, then cheapest normal building; immediately replaces idle or Energy/Research City Processes). All active unit and city modes persist cleanly across Save/Load inside .CivBESave files. Includes English and Polish localization. Requires Rising Tide.</Description>
    <Authors>JonasWit</Authors>
    <HideSetupGame>0</HideSetupGame>
    <AffectsSavedGames>0</AffectsSavedGames>
    <SupportsSinglePlayer>1</SupportsSinglePlayer>
    <SupportsMultiplayer>0</SupportsMultiplayer>
    <SupportsHotSeat>1</SupportsHotSeat>
    <SupportsMac>1</SupportsMac>
    <ReloadLandmarkSystem>0</ReloadLandmarkSystem>
    <ReloadStrategicViewSystem>0</ReloadStrategicViewSystem>
    <ReloadUnitSystem>0</ReloadUnitSystem>
  </Properties>
  <Dependencies>
    <Dlc id="$risingTideDlcId" minversion="0" maxversion="999" />
  </Dependencies>
  <References />
  <Blocks />
  <Files>
$filesBlock
  </Files>
  <Actions>
    <OnModActivated>
      <UpdateDatabase>Text/ModText_en_US.xml</UpdateDatabase>
      <UpdateDatabase>Text/ModText_pl_PL.xml</UpdateDatabase>
    </OnModActivated>
  </Actions>
  <EntryPoints>
    <EntryPoint type="InGameUIAddin" file="UI/InGame/SentryOverwatch.lua">
      <Name>SentryOverwatch</Name>
      <Description>Persistent Land/Naval, Air, and Orbital Overwatch</Description>
    </EntryPoint>
    <EntryPoint type="InGameUIAddin" file="UI/InGame/AutoHunt.lua">
      <Name>AutoHunt</Name>
      <Description>Autonomous Extermination and War Auto-Attack Modes</Description>
    </EntryPoint>
    <EntryPoint type="InGameUIAddin" file="UI/InGame/AutoBuild.lua">
      <Name>AutoBuild</Name>
      <Description>Per-City Auto-Build Buildings (Advisor Priority -> Cheapest Normal Building)</Description>
    </EntryPoint>
  </EntryPoints>
</Mod>
"@

[System.IO.File]::WriteAllText($modInfoPath, $modInfoXml, [System.Text.UTF8Encoding]::new($false))

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stagedDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $true)

Write-Output "Built mod folder: $stagedDir"
Write-Output "Built release zip: $zipPath"

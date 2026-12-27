<#
.SYNOPSIS
Generates the winget multi-file manifest for fluentdl-cli (DerekYang2.FluentDL.CLI).

.DESCRIPTION
Writes the version, installer and en-US locale manifests (schema 1.28.0) for the portable win-x64 and win-arm64
ZIPs that the CLI release workflow attaches to the GitHub release. The ZIPs hold fluentdl.exe and the fluentdl-cli.exe
compatibility alias at their root. Validate the output with: winget validate --manifest <OutDir>

.EXAMPLE
./scripts/generate-winget-manifest.ps1 -Version 1.0.0 -X64Sha256 <hash> -Arm64Sha256 <hash> -OutDir out/winget
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z]+(\.[0-9A-Za-z]+)*)?$')]
    [string] $Version,

    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string] $X64Sha256,

    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string] $Arm64Sha256,

    [Parameter(Mandatory)]
    [string] $OutDir,

    [ValidatePattern('^[A-Za-z0-9._-]*$')]
    [string] $TagPrefix = 'cli-v',

    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9-]{1,38}/[A-Za-z0-9._-]+$')]
    [string] $Repo = 'DerekYang2/FluentDL',

    # Release date for the installer manifest (yyyy-MM-dd). Defaults to today (UTC).
    [ValidatePattern('^\d{4}-\d{2}-\d{2}$')]
    [string] $ReleaseDate = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$identifier = 'DerekYang2.FluentDL.CLI'
$manifestVersion = '1.28.0'
$tag = "$TagPrefix$Version"
$downloadBase = "https://github.com/$Repo/releases/download/$tag"
$owner = $Repo.Split('/')[0]

$versionManifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.version.$manifestVersion.schema.json

PackageIdentifier: $identifier
PackageVersion: $Version
DefaultLocale: en-US
ManifestType: version
ManifestVersion: $manifestVersion
"@

# ArchiveBinariesDependOnPath puts the extracted folder on PATH instead of linking only fluentdl.exe, because the
# self-contained app loads the .NET runtime, hydrate-plugin.json and the bundled ffmpeg.exe from beside the exe. The
# folder also holds fluentdl-cli.exe, so both command names work.
$installerManifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.installer.$manifestVersion.schema.json

PackageIdentifier: $identifier
PackageVersion: $Version
MinimumOSVersion: 10.0.17763.0
InstallerType: zip
NestedInstallerType: portable
NestedInstallerFiles:
- RelativeFilePath: fluentdl.exe
  PortableCommandAlias: fluentdl
ArchiveBinariesDependOnPath: true
Commands:
- fluentdl
- fluentdl-cli
ReleaseDate: $ReleaseDate
Installers:
- Architecture: x64
  InstallerUrl: $downloadBase/fluentdl-cli-$Version-win-x64.zip
  InstallerSha256: $($X64Sha256.ToUpperInvariant())
- Architecture: arm64
  InstallerUrl: $downloadBase/fluentdl-cli-$Version-win-arm64.zip
  InstallerSha256: $($Arm64Sha256.ToUpperInvariant())
ManifestType: installer
ManifestVersion: $manifestVersion
"@

$localeManifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.defaultLocale.$manifestVersion.schema.json

PackageIdentifier: $identifier
PackageVersion: $Version
PackageLocale: en-US
Publisher: $owner
PublisherUrl: https://github.com/$owner
PublisherSupportUrl: https://github.com/$Repo/issues
Author: $owner
PackageName: FluentDL CLI
PackageUrl: https://github.com/$Repo
License: GPL-3.0
LicenseUrl: https://github.com/$Repo/blob/master/LICENSE
Copyright: Copyright (c) $owner
ShortDescription: Command-line music service and audio tools for catalog search, cross-service track matching, playlist inspection, and audio workflows.
Description: |-
  fluentdl is the headless command-line companion for the FluentDL music service and audio tools suite. It searches
  catalogs, matches tracks by metadata or ISRC across Qobuz, TIDAL, Deezer, Spotify, and YouTube, lists and exports
  playlists, resolves streams, and saves audio using your own service accounts. Commands emit structured JSON or JSON
  Lines for scripts, automation, and compatible host apps. Configure accounts with 'fluentdl auth login',
  'fluentdl config set', or FLUENTDL_* environment variables.
Moniker: fluentdl
Tags:
- audio
- audio-tools
- cli
- deezer
- flac
- music
- playlists
- qobuz
- spotify
- streaming
- tidal
ReleaseNotesUrl: https://github.com/$Repo/releases/tag/$tag
ManifestType: defaultLocale
ManifestVersion: $manifestVersion
"@

$null = New-Item -ItemType Directory -Force -Path $OutDir
$outFull = (Resolve-Path -LiteralPath $OutDir).Path
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$files = [ordered]@{
    "$identifier.yaml"                 = $versionManifest
    "$identifier.installer.yaml"       = $installerManifest
    "$identifier.locale.en-US.yaml"    = $localeManifest
}

foreach ($name in $files.Keys) {
    $path = Join-Path $outFull $name
    # winget expects LF or CRLF consistently; write LF with a trailing newline.
    $text = ($files[$name] -replace "`r`n", "`n").TrimEnd("`n") + "`n"
    [System.IO.File]::WriteAllText($path, $text, $utf8NoBom)
    Write-Output $path
}

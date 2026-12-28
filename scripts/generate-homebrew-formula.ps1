<#
.SYNOPSIS
Generates the Homebrew formula (Formula/fluentdl-cli.rb) for fluentdl-cli.

.DESCRIPTION
Writes a Homebrew formula for the self-contained macOS (arm64, x64) and Linux (arm64, x64) tar.gz archives attached to
a cli-v* GitHub release. Each archive bundles fluentdl, the fluentdl-cli compatibility alias, and its minimal
audio-only ffmpeg binary.

.EXAMPLE
./scripts/generate-homebrew-formula.ps1 -Version 0.1.1 -OsxArm64Sha256 <hash> -OsxX64Sha256 <hash> -LinuxArm64Sha256 <hash> -LinuxX64Sha256 <hash> -OutFile Formula/fluentdl-cli.rb
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z]+(\.[0-9A-Za-z]+)*)?$')]
    [string] $Version,

    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string] $OsxArm64Sha256,

    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string] $OsxX64Sha256,

    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string] $LinuxArm64Sha256,

    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string] $LinuxX64Sha256,

    [Parameter(Mandatory)]
    [string] $OutFile,

    [ValidatePattern('^[A-Za-z0-9._-]*$')]
    [string] $TagPrefix = 'cli-v',

    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9-]{1,38}/[A-Za-z0-9._-]+$')]
    [string] $Repo = 'DerekYang2/FluentDL'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$tag = "$TagPrefix$Version"
$downloadBase = "https://github.com/$Repo/releases/download/$tag"

$formula = @"
class FluentdlCli < Formula
  desc "Music service and audio tools CLI for search, track matching, and playlists"
  homepage "https://github.com/$Repo"
  version "$Version"
  license "GPL-3.0-only"

  on_macos do
    on_arm do
      url "$downloadBase/fluentdl-cli-$Version-osx-arm64.tar.gz"
      sha256 "$($OsxArm64Sha256.ToLowerInvariant())"
    end
    on_intel do
      url "$downloadBase/fluentdl-cli-$Version-osx-x64.tar.gz"
      sha256 "$($OsxX64Sha256.ToLowerInvariant())"
    end
  end

  on_linux do
    on_arm do
      url "$downloadBase/fluentdl-cli-$Version-linux-arm64.tar.gz"
      sha256 "$($LinuxArm64Sha256.ToLowerInvariant())"
    end
    on_intel do
      url "$downloadBase/fluentdl-cli-$Version-linux-x64.tar.gz"
      sha256 "$($LinuxX64Sha256.ToLowerInvariant())"
    end
  end

  def install
    libexec.install Dir["*"]
    chmod 0755, libexec/"fluentdl"
    chmod 0755, libexec/"fluentdl-cli"
    ffmpeg = libexec/"Assets/ffmpeg/bin/ffmpeg"
    chmod 0755, ffmpeg if ffmpeg.exist?
    bin.write_exec_script libexec/"fluentdl"
    bin.write_exec_script libexec/"fluentdl-cli"
  end

  test do
    assert_match "fluentdl config set", shell_output("#{bin}/fluentdl --help")
    assert_match "fluentdl config set", shell_output("#{bin}/fluentdl-cli --help")
    settings = testpath/"settings.json"
    settings.write("{}\n")
    ENV["FLUENTDL_SETTINGS_PATH"] = settings.to_s
    data = JSON.parse(shell_output("#{bin}/fluentdl check-settings"))
    assert_equal true, data["loaded"]
    assert_equal true, data["ffmpegAvailable"]
  end
end
"@

$parent = Split-Path -Parent $OutFile
if (-not [string]::IsNullOrWhiteSpace($parent)) {
    $null = New-Item -ItemType Directory -Force -Path $parent
}
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$text = ($formula -replace "`r`n", "`n").TrimEnd("`n") + "`n"
[System.IO.File]::WriteAllText($OutFile, $text, $utf8NoBom)
Write-Output (Resolve-Path -LiteralPath $OutFile).Path

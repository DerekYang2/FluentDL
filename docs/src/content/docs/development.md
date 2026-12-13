---
title: Building from source
description: Set up Visual Studio or the .NET 10 SDK to build and test FluentDL Desktop and FluentDL CLI from source.
---

## Requirements

- **Windows desktop app:** Visual Studio with the **Windows application development** workload (see [Microsoft's WinUI workload overview](https://devblogs.microsoft.com/visualstudio/dive-into-native-windows-development-with-new-winui-workload-and-template-improvements/)).
- **The .NET 10 SDK.** Required for both FluentDL Desktop and `FluentDL.Cli`. Visual Studio offers to install it when you open the solution.
- **[Git LFS](https://git-lfs.com/).** The bundled Windows FFmpeg binaries are stored with Git LFS.

## Get the code

```powershell
git lfs install
git clone https://github.com/DerekYang2/FluentDL.git
```

If you cloned before installing Git LFS, run `git lfs pull` inside the repository. Without it, `ffmpeg.exe` is a small text pointer file and conversions fail.

FluentDL bundles a minimal audio-only FFmpeg for each Windows architecture under `FluentDL/Assets/ffmpeg/win-x64` and `FluentDL/Assets/ffmpeg/win-arm64`. Each folder's `BUILD.txt` lists the FFmpeg version, libraries, and build flags. The build scripts live in [DerekYang2/ffmpeg-audio](https://github.com/DerekYang2/ffmpeg-audio).

## Build and run FluentDL Desktop

1. Open `FluentDL/FluentDL.sln` in Visual Studio. Open the solution file itself, not just the folder.
2. Run using the **FluentDL (Package)** launch profile.

### MarqueeText package

FluentDL uses an experimental Community Toolkit package that is not on nuget.org. `FluentDL/nuget.config` registers its feed, so package restore works automatically in most setups. If restore fails, add the feed manually:

1. In Visual Studio, open **Tools > Options > NuGet Package Manager > Package Sources**.
2. Add `https://pkgs.dev.azure.com/dotnet/CommunityToolkit/_packaging/CommunityToolkit-Labs/nuget/v3/index.json`.
3. Install `CommunityToolkit.Labs.WinUI.MarqueeText` version `0.1.250103-build.1988` with **Include prerelease** checked, or run `Install-Package CommunityToolkit.Labs.WinUI.MarqueeText -Version 0.1.250103-build.1988` in the Package Manager Console.

See the [package page](https://dev.azure.com/dotnet/CommunityToolkit/_artifacts/feed/CommunityToolkit-Labs/NuGet/CommunityToolkit.Labs.WinUI.MarqueeText/overview/0.1.250103-build.1988) for details.

## Build and test FluentDL CLI

`FluentDL.Cli` builds on Windows, macOS, and Linux with the .NET 10 SDK (no Visual Studio required on Linux or macOS):

```bash
# Build
dotnet build FluentDL.Cli/FluentDL.Cli.csproj -c Release

# Run core and CLI unit tests (on Linux/macOS, pass -f net10.0 for FluentDL.Cli.Tests)
dotnet test FluentDL.Core.Tests/FluentDL.Core.Tests.csproj -c Release
dotnet test FluentDL.Cli.Tests/FluentDL.Cli.Tests.csproj -c Release
```

For `auth login tidal` in local source builds of `FluentDL.Cli`, supply `FLUENTDL_TIDAL_DOWNLOAD_CLIENT_ID` or `FLUENTDL_TIDAL_DOWNLOAD_CONFIG_URL` at build time.

## Release packages

See [Packaging](/FluentDL/packaging/) for building desktop Store and sideload packages and publishing CLI releases.

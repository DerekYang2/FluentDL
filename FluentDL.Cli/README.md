# FluentDL CLI

Headless Windows command-line interface built on `FluentDL.Core` and `FluentDL.Sources`. It reads FluentDL's saved sign-ins and settings read-only, matches tracks across Qobuz, TIDAL, Deezer, and YouTube, downloads audio files, and resolves stream URLs or staged audio files over JSON stdin/stdout.

## Build

Requires the .NET 10 SDK on Windows:

```powershell
dotnet build FluentDL.Cli/FluentDL.Cli.csproj -c Release
```

The build writes `fluentdl-cli.exe` and `hydrate-plugin.json` to `FluentDL.Cli/bin/Release/net10.0-windows10.0.22621.0/`. When FluentDL's bundled `ffmpeg.exe` is present in `FluentDL/Assets/ffmpeg/`, the build copies it next to the executable automatically.

Run the CLI test suite with:

```powershell
dotnet test FluentDL.Cli.Tests/FluentDL.Cli.Tests.csproj -c Release
```

## Settings

`fluentdl-cli` never writes to FluentDL's settings files. It looks for settings in this order:

1. An explicit `--settings <path>` file (`LocalSettings.json` or a FluentDL settings export).
2. Packaged MSIX `ApplicationData.Current.LocalSettings` when running under FluentDL's package identity.
3. Unpackaged `%LOCALAPPDATA%\FluentDL\ApplicationData\LocalSettings.json`.
4. FluentDL's packaged WinRT `settings.dat` hive (release, then Dev).

Verify which sources are detected without printing secrets:

```powershell
.\FluentDL.Cli\bin\Release\net10.0-windows10.0.22621.0\fluentdl-cli.exe check-settings
```

## Commands

Run `fluentdl-cli --help` to list all options.

- `check-settings [--settings <path>]`: Prints JSON reporting where settings were loaded from and which sources have credentials configured.
- `download [options]`: Reads a JSON track list from stdin, downloads matching tracks, and writes JSONL progress events to stdout.
- `stream [options]`: Reads one JSON stream request from stdin and writes one compact JSON response line to stdout.
- `update-ytdlp [--ytdlp <path>] [--settings <path>]`: Locates `yt-dlp.exe` from `--ytdlp`, FluentDL's `ytdlp_path` setting, or `PATH`, runs `yt-dlp -U`, and prints a JSON report.

## Standalone usage

You can run `fluentdl-cli` from PowerShell or any script by piping JSON into `download`:

```powershell
'{"items":[{"id":1,"title":"Rush Over Me","artists":["Seven Lions"],"isrc":"TCACS1613932"}]}' |
  .\FluentDL.Cli\bin\Release\net10.0-windows10.0.22621.0\fluentdl-cli.exe download --out "D:\Music"
```

## Plugin manifest

`hydrate-plugin.json` is copied into the build output folder alongside `fluentdl-cli.exe`. Point a compatible host app at that manifest file to register the download action and stream providers.

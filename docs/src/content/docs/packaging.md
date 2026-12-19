---
title: Packaging
description: Build desktop Store and sideload packages, run GitHub Actions release workflows, and publish CLI releases.
---

FluentDL Desktop releases ship in two forms:

- **Store:** one unsigned MSIX per architecture, uploaded to Partner Center by hand. It depends on the Windows App SDK runtime, which the Store installs alongside FluentDL.
- **Sideload:** one ZIP per architecture for GitHub Releases, containing a self-contained MSIX (including the Windows App SDK) plus an installer script.

Both desktop forms include .NET, so users never install a runtime separately.

The packaging script lives in [FluentDL/PackageSelect](https://github.com/DerekYang2/FluentDL/tree/master/FluentDL/PackageSelect). `BuildPackages.cs` is a single C# file that `dotnet run` compiles and executes directly, and `build_packages.cmd` launches it.

## Release desktop with GitHub Actions

The [Release workflow](https://github.com/DerekYang2/FluentDL/actions/workflows/release.yml) runs `BuildPackages.cs` on GitHub:

1. Set the new version in `FluentDL/Package.appxmanifest` and `FluentDL/app.manifest`, and commit it to `master`.
2. Tag that commit with the version and push the tag, or start the workflow from the **Actions** tab with **Run workflow**:

   ```powershell
   git tag 4.0.0.0
   git push origin 4.0.0.0
   ```

3. The workflow checks that the version matches both manifests, builds the packages, installs and launches each sideload package on x64 and ARM64 runners, and creates a draft release with both ZIPs.
4. For versions ending in `.0`, download `FluentDL_<version>_x64.msix` and `FluentDL_<version>_arm64.msix` from the workflow run's **Artifacts** and upload them in Partner Center.
5. Edit the draft release notes under **Releases** and publish it. Nothing is public until then.

:::note
If you start the workflow with **Run workflow**, publishing the draft creates the tag and triggers the workflow a second time. That second run builds and tests the packages, then exits at **Draft release** without replacing the published release.
:::

If a run fails, fix the issue on `master`, then move the tag with `git push origin :refs/tags/4.0.0.0`, `git tag -f 4.0.0.0`, and `git push origin 4.0.0.0`.

Every pull request and push to `master` also builds test ZIPs under **Artifacts** (kept for 14 days).

## Release FluentDL CLI with GitHub Actions

The [CLI release workflow](https://github.com/DerekYang2/FluentDL/actions/workflows/cli-release.yml) tests on Windows, Linux, and macOS, bundles our minimal audio-only [FFmpeg](https://github.com/DerekYang2/ffmpeg-audio) across all six targets (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`), generates SHA-256 checksums and a WinGet manifest, and creates a draft release for tags matching `cli-v*` (such as `cli-v0.1.1`).

:::caution[Keep Desktop as the latest release]
Always publish CLI releases with **Set as the latest release** unchecked (or via `gh release edit cli-v<version> --draft=false --latest=false`). Desktop's `/releases/latest` update check relies on the latest release pointing to FluentDL Desktop.
:::

Optional automation workflows in `.github/workflows/cli-homebrew.yml` and `.github/workflows/cli-winget.yml` update the Homebrew tap and WinGet manifest when `HOMEBREW_TAP_TOKEN` or `WINGET_TOKEN` secrets are configured.

## Build desktop packages locally

### Requirements

- The .NET 10 SDK or later (runs the script and invokes `dotnet msbuild`).
- Visual Studio's Windows application development workload.

### Interactive and CLI usage

Double-click `FluentDL\PackageSelect\build_packages.cmd`, or run it from a terminal without options. It prompts for channel (`All`, `Store`, `Sideload`), architecture (`All`, `x64`, `arm64`), version, Windows Sandbox share copy, and whether to overwrite existing artifacts.

Building all four packages writes:

```text
artifacts\4.0.0.0\
    Store\x64\FluentDL_4.0.0.0_x64.msix
    Store\arm64\FluentDL_4.0.0.0_arm64.msix
    Sideload\FluentDL_4.0.0.0_x64.zip
    Sideload\FluentDL_4.0.0.0_arm64.zip
    logs\
```

Store versions must end in `.0` because the Store reserves the fourth number. Each sideload ZIP contains a `FluentDL_<version>_<architecture>` folder with the MSIX, `install_fluentdl.cmd`, and `install_fluentdl.ps1`.

To skip prompts, pass options from the `FluentDL` project folder:

```powershell
.\PackageSelect\build_packages.cmd --version 4.0.0.0
.\PackageSelect\build_packages.cmd --version 4.0.0.0 --channel Sideload --architecture x64
```

With options, the script exits without pausing and does not replace existing files unless `--overwrite` is passed. Run `build_packages.cmd --help` for every option. If you invoke `dotnet run --file BuildPackages.cs -- <options>` directly from the `FluentDL` folder, keep `--file` so `dotnet run` does not build `FluentDL.csproj` instead.

### Environment variables

Command-line options override environment variables:

| Option | Environment variable | When unset |
| --- | --- | --- |
| `--output` | `FLUENTDL_PACKAGE_OUTPUT` | `artifacts` in the project folder |
| `--sandbox-share` | `FLUENTDL_SANDBOX_SHARE` | No sandbox copy |
| `--msbuild` | `FLUENTDL_MSBUILD` | `dotnet msbuild` |

`--no-sandbox` skips the sandbox copy even if `FLUENTDL_SANDBOX_SHARE` is set. Set a persistent user variable with:

```powershell
[Environment]::SetEnvironmentVariable('FLUENTDL_SANDBOX_SHARE', 'C:\path\to\SandboxShare', 'User')
```

Restart terminals and Visual Studio afterwards.

### Test a sideload package in Windows Sandbox

1. Set `FLUENTDL_SANDBOX_SHARE` to a folder mapped into your Windows Sandbox configuration.
2. Build a sideload package. The script copies the unzipped folder into the share.
3. Inside the sandbox, open that folder and run `install_fluentdl.cmd` (accepting the administrator prompt).

Building ARM64 packages on an x64 PC does not test whether they launch on ARM hardware.

### What the script does

- Writes temporary copies of `store.appxmanifest.txt` or `sideload.appxmanifest.txt` and `app.manifest` with the requested version without modifying `FluentDL.csproj` or `Package.appxmanifest`.
- Builds `FluentDL.csproj` in Release mode under `obj\Packaging` and `bin\Packaging`.
- Verifies each MSIX's identity, version, architecture, unsigned status, file checksums, and Store runtime dependency rules.
- Writes nothing to the output folder if any build fails. Build logs are written to `artifacts\<version>\logs` (they contain local paths, so inspect them before sharing).
- Do not run two builds of the same package at the same time.

Release builds generate portable PDB files outside the ZIP. Keep the PDBs for each released version and architecture before rebuilding.

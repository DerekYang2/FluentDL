---
title: Installation
description: Install FluentDL on Windows from the Microsoft Store or a sideload package, and keep it up to date.
---

The Microsoft Store version is the easiest way to install FluentDL on Windows and receives updates automatically. Sideload packages from GitHub are for PCs without the Store.

:::tip[Using macOS, Linux, or the terminal?]
The cross-platform [FluentDL CLI](/FluentDL/cli/) runs on Windows, macOS, and Linux without the desktop app.
:::

## Microsoft Store

<a href="https://apps.microsoft.com/detail/9mx44km97x7x?referrer=appbadge&cid=Github&mode=full" target="_blank" rel="noopener noreferrer">
	<img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200" alt="Download from the Microsoft Store"/>
</a>

Install FluentDL from the [Microsoft Store](https://apps.microsoft.com/detail/9mx44km97x7x?referrer=appbadge&cid=Github&mode=full).

### From the command line

On Windows 11, you can install from the Store with the built-in `store` command:

```powershell
store install fluentdl
```

On Windows 10 and 11, you can also install the Store package with winget:

```powershell
winget install --id 9MX44KM97X7X --source msstore --accept-package-agreements --accept-source-agreements
```

## Sideload package

1. Download the ZIP for your PC from [Releases](https://github.com/DerekYang2/FluentDL/releases):
   - `FluentDL_<version>_x64.zip` for most PCs.
   - `FluentDL_<version>_arm64.zip` for Arm PCs, such as Snapdragon laptops.

   To check which you have, open Windows **Settings > System > About** and look at **System type**.
2. Unzip the archive.
3. Double-click `install_fluentdl.cmd` and accept the administrator prompt.

The script runs `Add-AppxPackage -Path <msix> -AllowUnsigned` and opens FluentDL. Windows only installs unsigned packages from an elevated prompt. If the script fails, run that command yourself from an administrator PowerShell window.

The package includes everything FluentDL needs, including .NET and the Windows App SDK.

<details>
<summary>Versions before 3.3.0.0</summary>

Packages before 3.3.0.0 install only after you trust their certificate. Use a newer release instead. If you need to install an older package, trust its `.cer` certificate under **Local Machine > Trusted Root Certification Authorities**, or turn on Windows Developer Mode and run `Install.ps1` with PowerShell.

</details>

## Updating

### From inside FluentDL

:::note[FluentDL 4.0 and later]
Updating from inside the app is available in FluentDL 4.0 and later. On older versions, update from the Microsoft Store or download the latest release from [Releases](https://github.com/DerekYang2/FluentDL/releases) and install it.
:::

Open **Settings > About > App updates** and press **Check for updates**.

![Settings > About with App updates](../../assets/screenshots/settings-app-updates.png)

- **Microsoft Store installs** update from the Store.
- **Sideloaded installs** on Windows 11 download and install updates from GitHub Releases. Installing needs administrator permission.

FluentDL waits for downloads, conversions, playlist uploads, and file writes to finish before it installs an update. Turn on **Update Notifications** in the same section to get notified when a new version is out.

### Microsoft Store installs before 4.0.0.0

- Open the Microsoft Store app and go to **Downloads** in the left navigation bar to update right away.
- On Windows 11, `store update fluentdl` checks for and installs Store updates.
- `winget upgrade` does not detect FluentDL Store updates. Update from FluentDL, the Store app, or `store update fluentdl` instead.

These options still work on 4.0.0.0 and later. In-app updates are optional; Store installs always update through the Store, and you can keep using the Store app or `store update` instead.

### Sideloaded installs before 4.0.0.0

Sideloaded installs on 4.0.0.0 and later can update from inside the app on Windows 11. If you are on an older sideload install, or you are on Windows 10, update by hand:

1. Download the latest ZIP for your PC from [Releases](https://github.com/DerekYang2/FluentDL/releases).
2. Unzip it.
3. Double-click `install_fluentdl.cmd` and accept the administrator prompt.

Your settings are kept, and you do not need to uninstall the old version first. Once you are on 4.0.0.0 on Windows 11, later updates can be installed from **Settings > About > App updates**.

## Check your version

FluentDL shows its version on the startup screen and under **Settings > About**.

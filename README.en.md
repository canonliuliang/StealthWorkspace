# Stealth · A private browser and encrypted media library for Windows 11

Right-click an image to save it to your encrypted local vault. Lock your workspace to clear the local browsing history for this session.

**[Visit the website](https://canonliuliang.github.io/StealthWorkspace/)　·　[Watch the 40-second demo](https://canonliuliang.github.io/StealthWorkspace/#film)　·　[Download for Windows](https://canonliuliang.github.io/StealthWorkspace/#download)**　·　[简体中文](README.md)

<p><a href="https://canonliuliang.github.io/StealthWorkspace/#film"><picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="docs/images/readme-hero-light.webp">
  <img src="docs/images/demo-save-to-vault.gif" width="1008" alt="Right-click the cove illustration and choose 加密保存到媒体库. A notification confirms the save. Open the full film.">
</picture></a></p>

*Recorded in RC4.4.2 with an isolated demo vault and sample pages.* [HD video and subtitles](https://canonliuliang.github.io/StealthWorkspace/#film) · [Installation and upgrades](docs/INSTALL.md) · [Privacy limits](docs/PRIVACY.md)

## Pick a set and find it again

<p><a href="https://canonliuliang.github.io/StealthWorkspace/#gallery"><picture>
  <source media="(max-width: 600px) and (prefers-color-scheme: dark)" srcset="docs/images/readme-detail-dark.webp">
  <source media="(max-width: 600px)" srcset="docs/images/readme-detail-light.webp">
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/readme-hero-dark.webp">
  <img src="docs/images/readme-hero-light.webp" width="984" alt="The picker beside the page shows dimensions and checkboxes for three images.">
</picture></a></p>

1. Open the picker (选择网页资源) beside the address bar. Filter by name, type or size. Check the full preview before selecting.
2. Choose 加密保存. Stealth tries the original when the site makes it accessible, then the displayed version. Duplicate images share one encrypted file. Failed items can be retried.
3. Open the batch (查看这批收藏) and name it. Find the collection later by name or search by recorded source site.

<details>
<summary>Watch the GIF · Select, preview, save and name the set</summary>

<p><a href="https://canonliuliang.github.io/StealthWorkspace/#film"><picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="docs/images/readme-preview-light.webp">
  <img src="docs/images/demo-batch-collection.gif" width="832" alt="Choose the illustrations, preview, encrypt and name the collection.">
</picture></a></p>

</details>

<p><a href="https://canonliuliang.github.io/StealthWorkspace/#gallery"><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/readme-collection-dark.webp">
  <img src="docs/images/readme-collection.webp" width="700" alt="The saved collection with all three images, file names, sizes and source sites.">
</picture></a></p>

## Keep your favorite sites while clearing session history

Save related sites as a group and reopen them from a new tab. Search, organize and edit bookmarks alongside the page.

<p><a href="https://canonliuliang.github.io/StealthWorkspace/#gallery"><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/readme-bookmarks-dark.webp">
  <img src="docs/images/readme-bookmarks-light.webp" width="984" alt="The bookmarks sidebar shows one website group and three links next to the active page.">
</picture></a></p>

Locking, ending the session or quitting normally clears local browsing history, download history and web cache. The main space retains persistent logins as long as the site allows.

## Lock the workspace when you step away

Press `Ctrl+Alt+B` to hide the workspace and lock the vault. You must unlock it again to return. An optional second password opens a separate decoy space. Its temporary bookmarks and site data are cleared when you lock it.

<details>
<summary>Watch the GIF · Lock, return and unlock a separate space</summary>

The update screen in this clip is the optional privacy cover. Entering the decoy space requires its own password.

<p><a href="https://canonliuliang.github.io/StealthWorkspace/#film"><picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="docs/images/readme-lock-light.webp">
  <img src="docs/images/demo-boss-key-decoy.gif" width="832" alt="The hotkey locks the workspace with a cover. A separate password opens the decoy space.">
</picture></a></p>

</details>

## Use it locally or opt in to sync

Choose local-only mode at first launch. If you sign in to Stealth, review the sync scope for bookmarks, website groups and media before enabling it. Data is encrypted locally before upload. Restoring a vault on a new PC still requires its original master password.

<p><a href="https://canonliuliang.github.io/StealthWorkspace/#gallery"><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/readme-cloud-dark.webp">
  <img src="docs/images/readme-cloud-light.webp" width="720" alt="The account page offers optional sign-in, password management, backup and transfer.">
</picture></a></p>

[All screenshots](https://canonliuliang.github.io/StealthWorkspace/#gallery) · [Release notes](https://github.com/canonliuliang/StealthWorkspace/releases) · [Media credits](docs/images/README.md)

## Download and install

Get the current public preview from [Windows downloads](https://canonliuliang.github.io/StealthWorkspace/#download). RC4.4.2 moved to a dedicated update domain. Older builds need [one manual upgrade](docs/INSTALL.md#更新与卸载).

Choose your architecture and check the [SHA-256 manifest for all four downloads](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/SHA256SUMS-ALL.txt) before running the file.

| Package | Windows x64 | Windows ARM64 |
| --- | --- | --- |
| **Installer (recommended)** | [x64 installer](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/Stealth-Setup-RC4.4.2-win-x64.exe) | [ARM64 installer](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/Stealth-Setup-RC4.4.2-win-arm64.exe) |
| Portable ZIP | [x64 ZIP](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/Stealth-RC4.4.2-win-x64.zip) | [ARM64 ZIP](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/Stealth-RC4.4.2-win-arm64.zip) |

- **Installer.** Installs for the current user in `%LOCALAPPDATA%\StealthWorkspace\App` by default, without administrator privileges. It creates Start menu and desktop shortcuts. You can uncheck the desktop shortcut during setup.
- **Portable ZIP.** Extract the entire archive to a permanent, writable folder and run `StealthWorkspace.exe` there.
- **Architecture.** Choose x64 for Intel or AMD and ARM64 for Windows on Arm. Browsing requires the [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/).

Before running the download, open PowerShell in the download folder. For the x64 installer, run the command below. For another package, substitute its file name. Compare the SHA-256 value with the entry for the **exact same file name** in the manifest. If the values differ, do not run the file.

```powershell
Get-FileHash .\Stealth-Setup-*-win-x64.exe -Algorithm SHA256
```

Current preview builds are unsigned. Windows may show a SmartScreen warning. A matching checksum cannot authenticate the publisher. Keep Windows protections enabled. Back up your vault and quit the old version normally before upgrading. [Installation, upgrades and moving to another PC (Chinese)](docs/INSTALL.md)

## Privacy and its limits

- **Site logins and browsing history.** The main space stores logins in a local WebView2 profile outside the vault’s encryption. The shield beside the address bar lets you clear data for one site or grant temporary device permissions. Sites may still record visits. A crash can leave local data behind. Stealth retries cleanup before you browse again.
- **Downloads and exports.** Ordinary attachments may be temporarily stored in plaintext while downloading. Originals kept in the downloads folder, exported media and exported bookmark HTML are plaintext. Clearing download history leaves those files in place.
- **Backups and migration.** A local `.swbackup` depends on the original Windows user account. Before moving to another PC, create a `.swtransfer` package with a separate passphrase. You still need the original vault password after restoring. Site logins are excluded from backups.
- **Sync scope.** The new account service provides separate controls for bookmarks and site groups (收藏夹与网站组) and the encrypted media library (加密媒体库). Media sync includes any configured decoy space. Browsing history and site logins stay local. Turning sync off leaves existing cloud copies in place.

**Stealth has not undergone an independent security audit.** The [privacy guide (Chinese)](docs/PRIVACY.md) covers data locations, network activity and the limits of cleanup.

## Frequently asked questions

**Is this a Microsoft browser?** Stealth is an independent project built with WinUI 3 and WebView2.

**What if I forget the master password?** There is no cloud recovery for the master password. An email verification code cannot reset it. Restoring a backup, transfer package or cloud copy still requires the original password to unlock the vault.

**Does it run on Windows 10?** Windows 11 is recommended. Compatibility testing on Windows 10 hardware is incomplete.

**Can I bring my bookmarks?** Export bookmarks as HTML from Chrome or another browser and import them into Bookmarks (收藏夹) in the main space. Stealth keeps the folder structure. Search or organize bookmarks in the sidebar, or save sites as a group (网站组) to open together. [Site groups and bookmarks](docs/WEBSITE-GROUPS.md) · [Media folders and rollback](docs/MEDIA-FOLDERS.md)

## Development and support

Stealth uses C#, WinUI 3 and WebView2. On Windows, install the .NET SDK specified in [global.json](global.json), then run `dotnet build` and `dotnet run`. [Development](docs/DEVELOPMENT.md) · [Build and validation](docs/VALIDATION.md) · [Contributing](CONTRIBUTING.md)

Since RC2.1.0, screen readers and local agents can use Windows UI Automation to interact with the unlock screen, open web pages and manage bookmarks. Once unlocked, a local agent can read all bookmarks in the current space, including subfolders. The application includes a PowerShell tool. [Agent examples and API reference](docs/AGENT-ACCESS.md)

Binary packages include the [GPL-3.0-only license](LICENSE), [Windows linking permission](WINDOWS-LINKING-EXCEPTION.txt), [third-party notices](THIRD-PARTY-NOTICES.md) and information on obtaining the corresponding source. [Dependencies and distribution](docs/LICENSING.md)

[Changelog](CHANGELOG.md) · [Troubleshooting](docs/TROUBLESHOOTING.md) · [Report a bug or suggest a feature](https://github.com/canonliuliang/StealthWorkspace/issues/new/choose) · [Report a vulnerability privately](SECURITY.md)

Since RC3.0.0, original Stealth source code has been licensed under [GNU GPL version 3 only (GPL-3.0-only)](LICENSE) with [additional linking permission for Windows components](WINDOWS-LINKING-EXCEPTION.txt).

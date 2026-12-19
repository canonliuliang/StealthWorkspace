# Stealth — A private browser and encrypted media library for Windows 11

[简体中文](README.md)

Save a single image from a web page or select several at once and encrypt them in a local vault (保险箱). Stealth clears local browsing history when you lock it or quit normally, while keeping site logins that can persist. It also includes a decoy space (诱饵空间) and a boss key (老板键).

**[Download for Windows](https://github.com/canonliuliang/StealthWorkspace/releases/latest)** · [Installation and upgrades](docs/INSTALL.md) · [Privacy and security limits](docs/PRIVACY.md)

For previews, open [all releases](https://github.com/canonliuliang/StealthWorkspace/releases). RC4.4.2 introduces a dedicated update domain. If you use an older build, [upgrade manually once](docs/INSTALL.md#更新与卸载).

Since RC3.0.0, original Stealth source code has been licensed under [GNU GPL version 3 only (GPL-3.0-only)](LICENSE) with [additional linking permission for Windows components](WINDOWS-LINKING-EXCEPTION.txt).

<!-- Replace with captures from a new build. Light docs/images/readme-hero-light.webp and dark docs/images/readme-hero-dark.webp. -->

<picture>
  <source media="(max-width: 600px) and (prefers-color-scheme: dark)" srcset="website/presentation/rc100-preview-dark-detail.webp">
  <source media="(max-width: 600px)" srcset="website/presentation/rc100-preview-light-detail.webp">
  <source media="(prefers-color-scheme: dark)" srcset="website/presentation/rc100-preview-dark.webp">
  <img src="website/presentation/rc100-preview-light.webp" width="1120" alt="Stealth previews a selected image next to the web page, with its dimensions and the version available to save.">
</picture>

*Screenshot from an earlier build. You can zoom in and check the dimensions before saving.* [Watch the 40-second demo of that build](https://canonliuliang.github.io/StealthWorkspace/#film)

## Why use Stealth?

- **Save images directly to the vault.** Right-click one image or open the page resource picker (选择网页资源) to filter by name, dimensions or format and save a batch.
- **Clear history and keep site logins.** Locking, ending a browsing session or quitting normally clears local browsing history, download history and web cache. The main space (主空间) keeps persistent logins for as long as the site allows.
- **Decoy space.** Set a second password and use it to unlock a separate space. Its bookmarks are separate from the main space. Locking clears the decoy space’s temporary bookmarks and site data.
- **Boss key.** Press `Ctrl+Alt+B` by default to hide the workspace and lock the vault. Enter the password for your space to return. Settings (设置) shows a warning if another app has claimed the shortcut.
- **Local media library (媒体库).** Files are encrypted in chunks and decrypted as needed for viewing or playback. Browse by collection (收藏集) or folder, or start a slideshow (轮播).
- **Optional cloud sync.** Starting with RC4.0.0, choose local use (仅在本机使用) or sign in (登录 Stealth) on first launch. With the new account service, you choose what to sync before uploads start. Stealth encrypts your data locally before sending it.

These descriptions cover the current source tree. Check the [release notes](https://github.com/canonliuliang/StealthWorkspace/releases/latest) for the features in the downloadable build.

## Save images from a web page in three steps

1. **Pick images.** Right-click an image and choose Save to encrypted library (加密保存到媒体库). For a batch, open the resource picker beside the address bar, select individual images or all current results (全选当前), then choose Save encrypted (加密保存).
2. **Check the results.** Stealth tries to fetch the original if the site provides one and your session can access it. Otherwise it tries the version on the page. The summary separates new saves, duplicates and failures. Retry just the failed items. Identical images in the same space share one encrypted file.
3. **Find them again.** Choose View this batch (查看这批收藏) and name the collection. Browse it in the library or search by source site if that information was saved. Named collections survive clearing the download history.

<!-- Replace with an actual collection or library screenshot at docs/images/readme-collection.webp. -->

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="website/presentation/rc100-collection-dark.webp">
  <img src="website/presentation/rc100-collection-light.webp" width="800" loading="lazy" alt="The encrypted library shows three saved images in the Tidal Studies collection, with file names, sizes and source sites.">
</picture>

*An earlier build showing a named collection of images saved together.*

<!-- Record in the app. Single image docs/images/demo-save-to-vault.gif, batch docs/images/demo-batch-collection.gif, boss key and decoy space docs/images/demo-boss-key-decoy.gif. -->

## Download and install

Choose one file from the [latest GitHub release](https://github.com/canonliuliang/StealthWorkspace/releases/latest) or [all releases including previews](https://github.com/canonliuliang/StealthWorkspace/releases). Use the matching checksum list from that release. Look for `SHA256SUMS-ALL.txt` for installers or `SHA256SUMS.txt` for ZIP files.

| Package | Windows x64 | Windows ARM64 |
| --- | --- | --- |
| **Installer (recommended)** | `Stealth-Setup-<version>-win-x64.exe` | `Stealth-Setup-<version>-win-arm64.exe` |
| Portable ZIP | `Stealth-<version>-win-x64.zip` | `Stealth-<version>-win-arm64.zip` |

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

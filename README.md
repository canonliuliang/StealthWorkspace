# Stealth — Windows 11 私密浏览器 + 加密媒体库

[English](README.en.md)

右键保存一张网页图片，或批量勾选多张，直接加密存进本机保险箱。锁定或正常退出时清理本次浏览记录，主空间保留网站允许延续的登录。还可用老板键隐藏窗口，用独立密码进入诱饵空间。

**[下载 Windows 版](https://github.com/canonliuliang/StealthWorkspace/releases/latest)** · [安装与升级](docs/INSTALL.md) · [隐私与安全边界](docs/PRIVACY.md)

使用预览版请看[全部发行记录](https://github.com/canonliuliang/StealthWorkspace/releases)。RC4.4.2 起使用独立更新域名，旧版用户请先[手动升级一次](docs/INSTALL.md#更新与卸载)。

从 RC3.0.0 起，Stealth 原创源码采用 [GNU GPL 第 3 版（GPL-3.0-only）](LICENSE)，附 [Windows 组件链接许可](WINDOWS-LINKING-EXCEPTION.txt)。

<!-- 用新版实机截图替换下方主图。浅色 docs/images/readme-hero-light.webp，深色 docs/images/readme-hero-dark.webp。 -->

<picture>
  <source media="(max-width: 600px) and (prefers-color-scheme: dark)" srcset="website/presentation/rc100-preview-dark-detail.webp">
  <source media="(max-width: 600px)" srcset="website/presentation/rc100-preview-light-detail.webp">
  <source media="(prefers-color-scheme: dark)" srcset="website/presentation/rc100-preview-dark.webp">
  <img src="website/presentation/rc100-preview-light.webp" width="1120" alt="Stealth 正在预览海岸亭的网页图片。预览窗显示图片的实际尺寸和将保存的版本，网页旁保留了已选图片。">
</picture>

*早期版本实机画面，新版截图待更新。保存前可以放大预览，检查网页提供的图片尺寸。* [看 40 秒早期实机演示](https://canonliuliang.github.io/StealthWorkspace/#film)

## 为什么用 Stealth

- **从网页直接加密保存。** 右键保存单张图片，或在「选择网页资源」中按名称、尺寸、格式筛选，批量存入媒体库。
- **清理记录，保留登录。** 锁定、结束浏览会话或正常退出时，清理本地浏览记录、下载记录和网页缓存。主空间保留可跨会话使用的登录，网站决定有效期。
- **诱饵空间。** 设置第二个密码，解锁时用它进入独立空间。这里的收藏夹与主空间分开，临时书签和网站数据在锁定后清除。
- **老板键。** 默认按 `Ctrl+Alt+B` 隐藏工作区并锁定保险箱，返回时需要重新输入对应空间的密码。快捷键被占用时可在设置中查看提示。
- **本机加密媒体库。** 媒体文件分块加密，查看或播放时按需解密。可以按收藏集或文件夹浏览，也可以让图片自动轮播。
- **可选云同步。** 从 RC4.0.0 起，首次启动可选「仅在本机使用」或「登录 Stealth」。使用新版账号服务时，先确认要同步的收藏夹与网站组、加密媒体库，资料在本机加密后再上传。

以上介绍当前源码的功能。下载版的具体变化见[发行说明](https://github.com/canonliuliang/StealthWorkspace/releases/latest)。

## 三步把网页图片收进保险箱

1. **挑图。** 右键图片，选「加密保存到媒体库」。想收整组时，从地址栏旁打开「选择网页资源」，勾选几张或点「全选当前」，再点「加密保存」。
2. **保存。** Stealth 优先尝试网站提供且当前会话能读取的原图，取不到时再尝试页面显示的版本。保存结果会区分新存、已有和失败的项目。可以单独重试失败项，同一空间里的重复图片共用一份加密文件。
3. **找回。** 点「查看这批收藏」，给这批图片起个名字。下次在媒体库按收藏集浏览，或按已记录的来源网站搜索。清除下载记录后，已命名的收藏集仍会保留。

<!-- 用新版收藏集或媒体库的实机截图 docs/images/readme-collection.webp 替换下图。 -->

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="website/presentation/rc100-collection-dark.webp">
  <img src="website/presentation/rc100-collection-light.webp" width="800" loading="lazy" alt="加密媒体库中的「潮间图册」收藏集，三张刚保存的图片各自显示文件名、大小和来源网站。">
</picture>

*早期版本的收藏集。命名后，可以一起查看同一批保存的图片。*

<!-- 实机演示待录制。右键保存 docs/images/demo-save-to-vault.gif，批量收藏 docs/images/demo-batch-collection.gif，老板键与诱饵空间 docs/images/demo-boss-key-decoy.gif。 -->

## 下载与安装

在 [GitHub Releases 最新发行页](https://github.com/canonliuliang/StealthWorkspace/releases/latest)或[全部发行记录](https://github.com/canonliuliang/StealthWorkspace/releases)中选择一个文件，并下载同一版的校验清单。安装包优先使用 `SHA256SUMS-ALL.txt`，ZIP 可使用 `SHA256SUMS.txt`。

| 下载方式 | Windows x64 | Windows ARM64 |
| --- | --- | --- |
| **安装包（推荐）** | `Stealth-Setup-<版本>-win-x64.exe` | `Stealth-Setup-<版本>-win-arm64.exe` |
| 便携版 ZIP | `Stealth-<版本>-win-x64.zip` | `Stealth-<版本>-win-arm64.zip` |

- **安装包**无需管理员权限，默认安装到 `%LOCALAPPDATA%\StealthWorkspace\App`，自动创建开始菜单和桌面快捷方式。桌面快捷方式可在安装时取消。
- **便携版**请完整解压到固定、可写的目录，再运行 `StealthWorkspace.exe`。
- **选择架构时**，Intel 或 AMD 电脑选 x64，Windows on Arm 电脑选 ARM64。浏览网页需要 [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)。

运行前在下载目录打开 PowerShell。以 x64 安装包为例，执行以下命令，将对应文件的 SHA-256 与清单中**同名文件**的值逐位核对。其他包请换成实际文件名。校验不一致时请勿运行。

```powershell
Get-FileHash .\Stealth-Setup-*-win-x64.exe -Algorithm SHA256
```

当前预览包未使用受信任的发布者证书签名，Windows 可能显示 SmartScreen 提示。校验值不能代替发布者签名，请保留系统保护。升级前先备份并正常退出旧版。[完整安装、更新与换机指南](docs/INSTALL.md)

<details>
<summary>发行记录、下载直链与 SHA-256 校验</summary>

这里的记录由发布流程写入，可能晚于实际发行。GitHub 的 Latest 页面可能仍显示较早的版本，预览版请核对下方标签和[发行记录](https://github.com/canonliuliang/StealthWorkspace/releases)。

<!-- public-release:start -->
**最新公开版本 · [RC4.4.2 (Preview)](https://github.com/canonliuliang/StealthWorkspace/releases/tag/RC4.4.2)**　2026-12-19 UTC

[Windows x64 ZIP](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/Stealth-RC4.4.2-win-x64.zip) · [Windows ARM64 ZIP](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/Stealth-RC4.4.2-win-arm64.zip) · [SHA-256](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/SHA256SUMS.txt)

- 桌面版从 updates.stealthworkspace.win 检查更新和下载程序。账号登录、云端同步和旧账号连接保持原样，检查更新无需登录。
- 更新服务暂时不可用时，预览版会在 GitHub 上查找两个架构均已上传并带校验清单的最新公开 RC，跳过草稿和仍在打包的版本。
- 下载后仍需独立核对 GitHub 发行摘要。GitHub API 限流时，改从同一版本的官方附件取得校验清单。校验失败不会安装。
- 从 RC4.4.1 或更早的旧更新地址切换时，请先手动安装一次本版或后续版本。选择与现有安装相同的架构和目录，保留本机数据。
- 已在隔离目录验证更新地址限制、下载回退、校验失败时停止安装，以及启动、锁定和「关于」页面。
<!-- public-release:end -->

</details>

## 隐私范围

- **网站登录与浏览记录。** 主空间的登录由本机 WebView2 配置保存，不受媒体保险箱加密保护。用地址栏的盾牌可清除单个网站的数据，或临时允许设备权限。网站仍能记录访问，异常退出后本机可能有残留，下次浏览前会重试清理。
- **下载与导出。** 普通附件接收期间会有明文暂存。保存在下载文件夹的原件、手动导出的媒体和书签 HTML 都是明文。清理下载记录不会删除这些文件。
- **备份与换机。** 本机备份 `.swbackup` 依赖原 Windows 用户。换机前可用独立口令创建 `.swtransfer` 迁移包，恢复后仍需原保险箱密码。网站登录不会随备份迁移。
- **同步范围。** 新版账号可分别开关「收藏夹与网站组」和「加密媒体库」。媒体同步包含已配置的诱饵空间。浏览历史和网站登录不随账号同步，关闭同步后云端已有副本仍保留。

**Stealth 尚未经过独立安全审计。** [隐私与数据说明](docs/PRIVACY.md)介绍了本机数据位置、网络通信和清理限制。

## 常见问题

**这是 Microsoft 官方浏览器吗？** Stealth 是使用 WinUI 3 和 WebView2 构建的独立项目。

**忘记主密码怎么办？** 没有云端找回渠道，邮箱验证码也不能重置主密码。恢复备份、迁移包或云端副本后，仍要用原密码解锁。

**支持 Windows 10 吗？** 目前建议使用 Windows 11。Windows 10 的兼容性尚未完成实机验证。

**原来的书签能带过来吗？** 在 Chrome 等浏览器导出书签 HTML，再从主空间的收藏夹导入，文件夹层级会保留。阅读时可以在侧栏搜索和整理收藏，也可以把常用站点存为网站组，一键打开。[网站组与收藏](docs/WEBSITE-GROUPS.md) · [媒体文件夹与回退](docs/MEDIA-FOLDERS.md)

## 开发与支持

项目使用 C#、WinUI 3 和 WebView2。在 Windows 上按 [global.json](global.json) 安装 .NET SDK，运行 `dotnet build` 和 `dotnet run`。[开发说明](docs/DEVELOPMENT.md) · [构建与验证](docs/VALIDATION.md) · [参与开发](CONTRIBUTING.md)

从 RC2.1.0 起，读屏器和本机 Agent 可以通过 Windows UI Automation 操作解锁界面、打开网页和整理收藏。解锁后，本机 Agent 可以读取当前空间所有收藏，包括子文件夹。程序随附 PowerShell 工具。[Agent 接入示例与接口参考](docs/AGENT-ACCESS.md)

二进制包包含 [GPL-3.0-only](LICENSE)、[Windows 组件链接许可](WINDOWS-LINKING-EXCEPTION.txt)、[第三方声明](THIRD-PARTY-NOTICES.md)和对应源码说明。[依赖与分发审查](docs/LICENSING.md)

[更新记录](CHANGELOG.md) · [故障排查](docs/TROUBLESHOOTING.md) · [报告问题或建议](https://github.com/canonliuliang/StealthWorkspace/issues/new/choose) · [私密安全报告](SECURITY.md)

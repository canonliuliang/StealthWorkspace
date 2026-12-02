# Stealth 私密浏览器

Stealth 是一款 Windows 11 浏览器。看到喜欢的图片时，可以在网页旁挑选、预览，直接保存到本机加密收藏集。关闭主空间时，本次浏览记录会清理，网站允许保留的登录下次还能接着用。

**[下载 Windows 版](https://canonliuliang.github.io/StealthWorkspace/#download)** · [看 40 秒实机演示](https://canonliuliang.github.io/StealthWorkspace/#film) · [安装与升级](docs/INSTALL.md)

<picture>
  <source media="(max-width: 600px) and (prefers-color-scheme: dark)" srcset="website/presentation/rc100-preview-dark-detail.webp">
  <source media="(max-width: 600px)" srcset="website/presentation/rc100-preview-light-detail.webp">
  <source media="(prefers-color-scheme: dark)" srcset="website/presentation/rc100-preview-dark.webp">
  <img src="website/presentation/rc100-preview-light.webp" width="1120" alt="Stealth 正在预览海岸亭的网页图片。预览窗显示图片的实际尺寸和将保存的版本，网页旁保留了已选图片。">
</picture>

*RC1.0.0 实机画面。保存前可以放大检查图片，看清网页实际提供的版本。*

## RC3.0.0 本机版

新标签页可以把常用站点保存成组，一键打开。媒体库可以在原有展示方式和加密文件夹之间切换。站点盾牌里可调整临时设备权限。本机 Agent 可以读取已解锁空间的全部收藏，包括子文件夹。[网站组用法](docs/WEBSITE-GROUPS.md) · [文件夹管理与回退](docs/MEDIA-FOLDERS.md) · [Agent 接口](docs/AGENT-ACCESS.md) · [设备信息与隐私](docs/PRIVACY.md)

## 把网页图片收进保险箱

1. **挑图。** 右键一张图片，选「加密保存到媒体库」。想收整组时，从地址栏打开「选择网页资源」，按名称、尺寸或格式筛选，再勾选几张或全选。
2. **保存。** Stealth 优先尝试网页声明且当前会话可访问的原图。回执会列出新存、已有和失败的项目，失败项可以单独重试。重复图片共用一份加密文件。
3. **找回。** 点「查看这批收藏」，把这批图片命名为收藏集。以后在媒体库中按集合浏览，也能搜索来源网站。清除下载记录后，已命名的收藏集仍然保留。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="website/presentation/rc100-collection-dark.webp">
  <img src="website/presentation/rc100-collection-light.webp" width="800" loading="lazy" alt="加密媒体库中的「潮间图册」收藏集，三张刚保存的图片各自显示文件名、大小和来源网站。">
</picture>

## 浏览记录、网站登录和文件分别管理

- **下次接着用网站。** 主空间在锁定或正常退出时清理本地浏览与下载记录、网页缓存，并保留网站登录。地址栏的盾牌可以单独清除某个网站的数据。
- **带上原有书签。** 从 Chrome 等浏览器导入书签 HTML，文件夹层级会保留。阅读时可以在侧栏搜索或整理收藏夹。
- **在本机看图和播放媒体。** 保险箱里的文件分块加密，查看或播放时按需解密。主密码保护保险箱，设置中可以创建和校验备份。

## 安装

Intel 和 AMD 电脑选 **Windows x64**，骁龙等 Windows on Arm 电脑选 **Windows ARM64**。把 ZIP 完整解压到固定目录，再打开 `StealthWorkspace.exe`。升级前先备份并正常退出旧版。浏览器需要 Microsoft Edge WebView2 Runtime。[下载与校验](https://canonliuliang.github.io/StealthWorkspace/#download) · [完整安装指南](docs/INSTALL.md)

<details>
<summary>发行记录、安装包直链与 SHA-256 校验</summary>

<!-- public-release:start -->
**最新公开版本 · [RC1.0.0 (Preview)](https://github.com/canonliuliang/StealthWorkspace/releases/tag/RC1.0.0)**　2026-11-28 UTC

[Windows x64 ZIP](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC1.0.0/Stealth-RC1.0.0-win-x64.zip) · [Windows ARM64 ZIP](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC1.0.0/Stealth-RC1.0.0-win-arm64.zip) · [SHA-256](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC1.0.0/SHA256SUMS.txt)

- 设置和锁页加入「关于 Stealth」。可以查看当前版本、真实构建时间、发布状态、最后公开版本、源码提交、许可声明和本次变化，并复制构建诊断信息。
- 产品编号、构建身份和发布渠道分别记录。每个完成版本对应一个本地 Git 标签，公开发行沿用已核验的代码提交。
- 修正开发构建会沿用公开 Preview 标识、官网检查跟随本地而非公开版本的问题。原有 R 系列和早期 Preview 版本保留在历史记录中。
- 构建包与测试缓存按用途管理，保留可核验的本地构建和最近三次公开发行的双架构下载；加密数据、网站登录资料和进行中的其他任务单独保护。
- 批量网页收藏遇到 Windows 短暂占用加密目录时会重试原子提交，取消和锁库时回滚。关闭浏览器时，为已完成浏览记录清除后的磁盘缓存清理保留独立的限时等待。
<!-- public-release:end -->

</details>

## 隐私范围

网页选图可以直接加密入库。网站发起的普通附件在接收期间会有明文暂存，手动导出的文件和书签 HTML 也是明文。主空间的网站登录由本机 WebView2 配置保存。本机备份依赖原 Windows 用户，换机可在支持迁移包的版本中使用独立口令迁移保险箱。Stealth 尚未经过独立安全审计。[隐私与数据说明](docs/PRIVACY.md)

## 开发与支持

项目使用 C#、WinUI 3 和 WebView2。在 Windows 上按 `global.json` 安装 .NET SDK，运行 `dotnet build` 和 `dotnet run`。从 RC3.0.0 起，Stealth 原创源码采用 GNU GPL 第 3 版，附 Windows 组件链接许可。二进制包包含许可证、第三方声明和对应源码说明。[GPL-3.0-only](LICENSE) · [Windows 链接许可](WINDOWS-LINKING-EXCEPTION.txt) · [依赖与分发审查](docs/LICENSING.md)

RC2.1.0 起，读屏器和本机 Agent 可通过 Windows UI Automation 解锁、打开网页和整理收藏。PowerShell 工具随程序提供。[接入示例和接口参考](docs/AGENT-ACCESS.md)

[开发说明](docs/DEVELOPMENT.md) · [构建与验证](docs/VALIDATION.md) · [更新记录](CHANGELOG.md) · [故障排查](docs/TROUBLESHOOTING.md) · [问题反馈](https://github.com/canonliuliang/StealthWorkspace/issues) · [安全报告](SECURITY.md)

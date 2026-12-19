## Stealth · Windows 11 私密浏览器与加密媒体库

右键保存一张网页图片，或一次挑选多张，存进本机加密收藏集。离开时按 `Ctrl + Alt + B`，锁定工作区并清理本次浏览记录。

**[访问官网](https://canonliuliang.github.io/StealthWorkspace/) · [观看 40 秒实机演示](https://canonliuliang.github.io/StealthWorkspace/#film) · [下载 Windows 版](https://canonliuliang.github.io/StealthWorkspace/#download)**

[![Stealth RC4.4.2，点击播放网页挑图、加密保存和锁定的实机演示](https://canonliuliang.github.io/StealthWorkspace/release/RC4.4.2/film-rc442-poster.jpg)](https://canonliuliang.github.io/StealthWorkspace/#film)

[下载 1080p 影片](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/Stealth-RC4.4.2-Demo-1080p60.mp4) · [中文字幕](https://canonliuliang.github.io/StealthWorkspace/release/RC4.4.2/demo-rc442-zh.vtt) · [English subtitles](https://canonliuliang.github.io/StealthWorkspace/release/RC4.4.2/demo-rc442-en.vtt) · [全部截图](https://canonliuliang.github.io/StealthWorkspace/#gallery)

## Windows 11 下载

这是 **RC4.4.2 公开预览版**。首次安装建议选安装包。已有资料的用户请先在设置里创建并验证备份，正常退出 Stealth 后再升级。

| 电脑类型 | 安装包 | 便携版 |
| --- | --- | --- |
| Intel 或 AMD · x64 | [下载 x64 安装包](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/Stealth-Setup-RC4.4.2-win-x64.exe) | [下载 x64 ZIP](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/Stealth-RC4.4.2-win-x64.zip) |
| Windows on Arm · ARM64 | [下载 ARM64 安装包](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/Stealth-Setup-RC4.4.2-win-arm64.exe) | [下载 ARM64 ZIP](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/Stealth-RC4.4.2-win-arm64.zip) |

**下载后请核对 SHA-256。** [完整校验清单 SHA256SUMS-ALL.txt](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/SHA256SUMS-ALL.txt) 包含上面四个文件。[SHA256SUMS.txt](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/SHA256SUMS.txt) 仅列出两个 ZIP。本预览版未使用受信任的发布者证书签名。

[安装、升级与换机](https://github.com/canonliuliang/StealthWorkspace/blob/main/docs/INSTALL.md) · [隐私与数据说明](https://github.com/canonliuliang/StealthWorkspace/blob/RC4.4.2/docs/PRIVACY.md) · [本版源码](https://github.com/canonliuliang/StealthWorkspace/tree/RC4.4.2)

**从 RC4.4.1 或更早版本升级**　请手动安装一次，选择和原安装相同的架构与目录。此后可在 Stealth 内检查更新，无需登录。

## 更新服务迁移

- 桌面版从 `updates.stealthworkspace.win` 检查更新和下载程序。账号登录、云端同步和旧账号连接保持原样，检查更新无需登录。
- 更新服务暂时不可用时，预览版会在 GitHub 上查找两个架构均已上传并带校验清单的最新公开 RC，跳过草稿和仍在打包的版本。
- 下载后仍需独立核对 GitHub 发行摘要。GitHub API 限流时，改从同一版本的官方附件取得校验清单。校验失败不会安装。
- 从 RC4.4.1 或更早的旧更新地址切换时，请先手动安装一次本版或后续版本。选择与现有安装相同的架构和目录，保留本机数据。
- 已在隔离目录验证更新地址限制、下载回退、校验失败时停止安装，以及启动、锁定和「关于」页面。

<!-- reviewed-source: d442f5fdc5ba59bcc98d854349a51ccd879a17a0 -->

# Stealth RC4.4.2 · 实机素材与使用范围

[观看演示](https://canonliuliang.github.io/StealthWorkspace/#film) · [界面画廊](https://canonliuliang.github.io/StealthWorkspace/#gallery) · [逐文件 SHA-256](../../website/presentation/media/RC4.4.2.json)

2026 年 12 月 19 日在 Windows 11 ARM64 上拍摄，使用 [RC4.4.2 标签的桌面源码](https://github.com/canonliuliang/StealthWorkspace/tree/d442f5fdc5ba59bcc98d854349a51ccd879a17a0)。拍摄使用同提交的 Debug 构建以启用隔离测试库。浏览器、资源面板、收藏和锁屏均为实际运行的 WinUI 3 与 WebView2 界面。首次安装请使用[正式发布的附件](https://github.com/canonliuliang/StealthWorkspace/releases/tag/RC4.4.2)。

| 内容 | 来源与用途 |
| --- | --- |
| 主图、预览、收藏集、收藏夹、隐私设置、锁屏与同步 | 本版实机的浅色与深色截屏。手机优先展示网页收藏面板的局部。图中网页、密码及收藏为隔离演示资料。 |
| [右键保存](demo-save-to-vault.gif)、[批量收藏](demo-batch-collection.gif)、[锁定与诱饵空间](demo-boss-key-decoy.gif) | 从本次原速屏幕录制选段，缩放、裁切并调色板量化。保留原生交互、鼠标轨迹和结果。 |
| [完整版](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC4.4.2/Stealth-RC4.4.2-Demo-1080p60.mp4) · [静音片段](demo-rc442-preview.mp4) · [封面](film-rc442-poster.jpg) · [分享图](stealth-rc442-social.jpg) | 40 秒完整版按原速剪辑，1920 × 1080，60 fps。首页片段 8 秒，无音轨。封面和分享图取自本版实机素材。 |
| [省流影片](demo-rc442-stream.mp4) · [轻量封面](film-rc442-poster.webp) · [浅色首屏](hero-rc442-light.webp) · [深色首屏](hero-rc442-dark.webp) | 官网用同版原片转码生成的 1080p60 省流版本保留 2400 帧、原时长、声音和两种字幕。轻量图片来自上面的原始实机截图与封面。播放器可切换码率，下载入口始终提供原片。 |
| [简体中文](demo-rc442-zh.vtt) · [English](demo-rc442-en.vtt) | 原创字幕，每种语言 10 条。影片有底部中文题注，另提供可开启的中英文字幕轨。 |
| 图标和字标 | 使用[品牌源文件](../design/brand/identity.js)中的原始路径。品牌、软件画面及本片用于 Stealth 项目、发布页和作者作品展示。 |
| 网页道具 | 《海岸来信》三幅插画、潮纹和演示网页为项目制作。虚构建筑图来自项目早期宣传素材中使用 ImageGen 生成的海岸亭图像，沿用原项目的使用范围。没有使用旧版软件界面。 |
| 音乐和音效 | 在项目可重制的原创曲目《纸间》基础上重新编排，合成操作提示音。没有第三方成曲或桌面录音。画面中的系统字体已栅格化，未随包分发字体文件。 |

演示在 28 秒附近触发老板键。黑底转圈是选定的伪装画面，随后返回锁屏并用独立的测试密码进入诱饵空间。录制只使用合成浏览和媒体数据，未分发原始会话、数据目录或私密凭证。

## 发布时如何核对

- 网站使用 `website/presentation/media/<RC 编号>.json` 固定拍摄版本、桌面源码提交、构建标识、所有素材及安装包摘要。上述来源和使用范围适用于清单中对应类别的每个文件。历史版本按各自的 Git 提交和 Release 保存。
- 更新图片与动图后同步更新中英文 README、作品页及校验清单。运行 `node --test website/presentation/media.test.mjs`。新版不得复用旧版拍摄标识。仅在获得对应版本与提交的授权后，才上传影片和发布页面。
- 完整影片在 GitHub Release 单独托管。官网部署时从对应版本下载，再次校验字节，和字幕一起放在同源的版本目录中。作品页也按版本独立校验。安装包、标签和更新清单不由素材脚本生成或覆盖。
- 从 RC4.4.2 开始，`node tools/publication.mjs verify --version <版本> --commit <桌面源码完整提交>` 还会读取 GitHub Latest、两种语言的首页、官网、个人站和更新清单。它下载各页面引用的宣传素材，逐个核对摘要。如果默认入口、当前客户端更新清单或宣传页面落后，渠道报告会保留具体错误，发布核验无法通过。
- 新版默认创建为 GitHub 预发行版。只有所有者批准将这版设为默认入口后，才取消 GitHub 的预发行标记并设为 Latest，保留产品的 Preview 标识。未完成这一步时，核验显示待处理。旧客户端使用独立的更新地址，报告在 `presentation.legacyUpdates` 单列迁移结果。此项不会改变新版渠道状态。旧地址仍返回旧版时，用户可备份后手动安装一次新版。

**English.** Recorded from the RC4.4.2 source on Windows 11 ARM64 using the isolated Debug test mode. All sample browsing and media are staged. Native actions were captured in real time and edited at normal speed. The dark update screen is the configured privacy cover. The artwork, score and sound effects are used for Stealth and its author's portfolio. The [manifest](../../website/presentation/media/RC4.4.2.json) identifies the source commit, capture build, media and package checksums.

# Stealth 私密浏览器

面向 Windows 的原生浏览器与本地加密媒体工作台。基于 WinUI 3、Windows App SDK 和 Microsoft Edge WebView2。

**RC1.0.0 是新版本体系建立时的本机开发基线。** 从锁页右上角「⋯ → 关于」或「设置 → 关于」可核对实际运行的版本、构建时间和发布状态。当前开发版本和最近一次已公开版本均记录在 [version.json](version.json)，下方只列已经公开的下载。

<!-- public-release:start -->
**最新公开版本 · [RC1.1.0 (Preview)](https://github.com/canonliuliang/StealthWorkspace/releases/tag/RC1.1.0)**　2026-11-28 UTC

[Windows x64 ZIP](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC1.1.0/Stealth-RC1.1.0-win-x64.zip) · [Windows ARM64 ZIP](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC1.1.0/Stealth-RC1.1.0-win-arm64.zip) · [SHA-256](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC1.1.0/SHA256SUMS.txt)

- 伪装标题同步到锁屏。新建保险箱和恢复备份从不同入口进入，主密码有强度反馈，诱饵密码可在第二步跳过。
- 新标签页可直接搜索、打开收藏夹和最近关闭的标签，或在打开网页后选择资源。锁定菜单可以结束会话，网站数据按范围和内容分别确认。
- 加密库提供两档缩略图和列表视图，支持跨项选择、加入收藏集，以及从查看器返回原筛选和浏览位置。导入时可以选择并记住是否覆写原文件。
- 资源侧栏显示选择数和实际保存数。清理页按来源分组，扫描总量和所选总量分开显示。设置支持分类浏览、跨分类搜索和窄窗切换。
<!-- public-release:end -->

### 把喜欢的留下

40 秒短片记录了三张网页图片从浏览器进入加密收藏集、再锁定工作空间的过程。片中界面摄于 RC1.0.0。

[在线观看](https://canonliuliang.github.io/StealthWorkspace/#film) · [下载 4K 成片](https://github.com/canonliuliang/StealthWorkspace/releases/download/RC1.1.0/Stealth-RC1.0.0-Fluent-4K60.mp4)

[官网](https://canonliuliang.github.io/StealthWorkspace/) · [安装和升级](docs/INSTALL.md) · [问题反馈](https://github.com/canonliuliang/StealthWorkspace/issues)

WebView2 会话可能写入磁盘。保险箱备份依赖原 Windows 用户的 DPAPI。项目尚未接受独立安全审计。

![历史界面：R16.1 新标签页右侧展开收藏夹，列出「稍后观看」中的网页](website/assets/r161-favorites-sidebar.png)

## 使用右侧收藏夹

- **边读边选。** 从地址栏右侧的「收藏夹」打开面板。单击文件夹逐层浏览，单击链接在当前标签打开。Ctrl+单击或鼠标中键在后台新标签打开链接。展开面板时，网页保留原有宽度和阅读位置。
- **搜索和整理。** 搜索栏跨文件夹查找名称与网址，并显示结果所在位置。在面板中可以收藏本页、添加链接、新建文件夹。右击条目选择「编辑或移动…」，即可修改名称或位置。切换标签或收起收藏夹后，可以回到本次会话正在浏览的文件夹。
- **从 Chrome 迁入。** 在主空间收藏夹的「… → 从 Chrome 导入…」中选择书签 HTML，也可从这里导出收藏。导出文件含标题与完整网址，请按明文资料保管。[导入和升级指南](docs/INSTALL.md)

主空间可以保留网站的登录，退出时会清理本地访问记录。地址栏盾牌分别管理 Cookie、离线数据和权限。下载目录可查看以前保存的文件，并将选中的文件复制进加密媒体库，原始下载按明文保留。[日常浏览验收与测量](docs/R161-DAILY-BROWSING.md) · [隐私说明](docs/PRIVACY.md) · [上一维护版](https://github.com/canonliuliang/StealthWorkspace/releases/tag/v2026.11.21-r16.1-preview.2.1)

## 收藏网页资源

打开网页，点击地址栏右侧的「选择网页资源」，或按 Ctrl+J 从下载面板进入。收藏栏与网页并排，窄窗口下停靠在网页下方。边滚动边勾选新出现的图片，可以按名称、格式、宽高筛选，按面积排序。「已选」开关显示数量，可以找回被筛选隐藏或已滚出网页列表的选择。点卡片的放大按钮查看页面版本。网页声明的原件和高清候选另有标记。单张图片也可以右键选择「加密保存到媒体库」。

保存后，本批结果会显示新存、已有、失败和取消的数量。可以只重试仍有效的失败项，或点「查看这批收藏」打开加密媒体库。想以后再找，在库内点「保存为收藏集」并命名。同一文件可以属于多个收藏集，清除下载记录会保留已命名的集合。媒体库也支持按来源域名搜索。网站发起的普通附件默认先临时接收，再加密入库，其保存方式与来源记录可在「下载与加密收藏」设置中调整。[下载数据的保存与清理](docs/PRIVACY.md) · [设计依据与实机验证](docs/VALIDATION.md#网页加密收藏--本机开发版)

## R16.1 首次预览的变化

- **迁移收藏。** 在设置中按 Ctrl+F 搜索「收藏」，可导入其他浏览器导出的 HTML，自动去重。主空间能导出明文 HTML。诱饵空间有独立的临时收藏，锁定后清空。
- **修复一个网站。** 清理本站离线存储时保留登录 Cookie、其他来源和其他顶层站点的存储分区。Ctrl+H 可在本次会话内按标题或网址查历史。
- **保护工作区。** 可以开启「跟随 Windows 锁定工作台」。锁屏、断开会话或睡眠会撤销解锁并结束网页会话。新安装默认保留系统 DNS 缓存。
- **保护已有数据。** 设置被占用时保留原件。备份校验完成后才替换目标文件，恢复时会检查已有密文是否与待恢复文件一致。[数据完整性验收](docs/R161-DATA.md)
- **分享网页。** 在「更多操作」中选择「复制净化链接」，移除已知跟踪参数。保留业务参数、片段和当前页面，遇到识别出的签名、登录、支付或令牌链接会提示。
- **改善地址栏输入。** 粘贴含用户名和密码的裸地址时会阻止误发给搜索引擎。大量收藏的增量筛选和编辑索引也已调整。[实测结果](docs/R161-PERFORMANCE.md)

## 日常使用

- **浏览**：多标签、搜索与网址识别、本地收藏/会话历史建议、标签搜索、原生查找与缩放、可恢复关闭标签。
- **下载与收藏。** 跨标签查看任务，暂停、继续、取消或重试。网页收藏依赖来源标签，普通附件可在关闭来源标签后继续下载。
- **阅读图片**：网页和本地图片阅读器均支持左右键或 Page Up / Page Down 切图，0 适应窗口，1 显示原始尺寸，W 适应宽度，R 旋转，F 全屏。
- **存放媒体**：分块 AES-GCM 加密、按需解密播放、媒体筛选与本机备份完整性检查。
- **会话与资源**：空标签按需创建内核；后台标签尝试休眠，保留表单；音频、下载和全屏页面受保护。
- **原生桌面**：深浅主题、系统动画偏好、快捷键、带图标的桌面和开始菜单入口。

## 开始使用

1. 在 Releases 选择 `win-x64`（Intel / AMD）或 `win-arm64`（Windows on Arm）。
2. 完整解压到固定目录，打开 `StealthWorkspace.exe`。请勿在 ZIP 内运行。
3. 按 [安装指南](docs/INSTALL.md) 创建快捷方式，用非重要文件先验证导入与导出。

发布包包含 .NET 与 Windows App SDK；浏览器需要 Microsoft 官方 WebView2 Runtime。未签名预览版可能触发 SmartScreen，由使用者判断是否信任，不建议关闭系统保护。

## 开发与检查

需要 Windows 和 .NET SDK 10.0.401；目标框架为 .NET 10 LTS，自包含发布包固定使用 10.0.15 运行时。

```powershell
dotnet build
dotnet run
# 打包并执行核心自检
./tools/Build-Release.ps1 -Runtime win-arm64
# 官网本地预览
node tools/site.mjs serve
```

两个架构分别在原生 Windows runner 上构建、自检。各次发行的测试环境和公开包验收日期见验证记录。[开发说明](docs/DEVELOPMENT.md) · [r16.1 研究与架构](docs/R161-REVIEW.md) · [公开包与发布渠道验收](docs/VALIDATION.md) · [首次预览发布记录](https://github.com/canonliuliang/StealthWorkspace/releases/tag/v2026.11.21-r16.1-preview) · [构建记录](https://github.com/canonliuliang/StealthWorkspace/actions/workflows/build.yml)

### 从源码运行 RC1.1.0

在新的源码目录中运行以下命令。标签固定了下载包对应的源码；官方 ZIP 的构建编号和校验值见上方发行记录。

```powershell
git switch --detach RC1.1.0
dotnet build
dotnet run
```

后续产品改动按[版本规约](VERSIONING.md)在开发分支领取新编号。

## 使用前应了解

锁定和加密帮助保护本地内容。同用户恶意程序、管理员和内核级取证超出本应用的保护范围。主空间的网站数据保存在本机，异常退出后浏览记录的清理可能延迟。已入库的收藏和用户选择保存在主空间下载文件夹里的文件都会保留。捕获排除和文件清理受 Windows 与硬件实现限制。详见 [隐私与数据说明](docs/PRIVACY.md)。

[故障排查](docs/TROUBLESHOOTING.md) · [更新记录](CHANGELOG.md) · [安全报告](SECURITY.md) · [参与开发](CONTRIBUTING.md)

项目尚未选择开源许可证；公开可见不等于授予任意使用、修改或再分发权。第三方组件遵循各自许可证。Stealth 是独立项目，与 Microsoft 无隶属关系。

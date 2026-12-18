# Stealth 发布与推广检查清单

每次发行复制一份清单，填入目标版本、完整提交 SHA 和验证日期。版本和渠道状态以[版本规约](../VERSIONING.md)及实测结果为准。本文件不授予推送或发布权限。

## Codex 已完成（仅本地）

- [x] 核对 [GPL-3.0-only](../LICENSE) 和 [Windows 组件链接许可](../WINDOWS-LINKING-EXCEPTION.txt)，检查本机文档中的许可表述。
- [x] 整理[中文 README](../README.md)、[英文 README](../README.en.md) 和[安装指南](INSTALL.md)，保留现有实机图和自动生成的发行记录。
- [x] 更新 Bug 与 PR 模板，补充功能建议和私密安全报告入口，标明历史发布说明的适用范围。

## 需人工完成

**以下步骤均由所有者人工完成。** 发布前、发布后分别记录核验结果。任何一项尚未验证时保留空框。

### 1. 确定版本和源码

- [ ] 选择 RC4.3.1 或之后的已验收版本。若需要后续改动，按 [AGENTS.md](../AGENTS.md) 和 [VERSIONING.md](../VERSIONING.md) 完成对应版本的构建、回归和本机验收。保留原有标签指向。
- [ ] 记录产品版本、对外显示名称、附注标签、完整提交 SHA 和双架构验证结果。核对拟发布的功能和说明确实属于该提交。
- [ ] 先审阅本机分支与 `main` 的差异，确认要合并的代码、文档、素材与许可范围。核对 `LICENSE`、`WINDOWS-LINKING-EXCEPTION.txt`、`THIRD-PARTY-NOTICES.md` 和[分发说明](LICENSING.md)。
- [ ] 在拟合并的文件树中检查 [Agent 接口](AGENT-ACCESS.md)、[许可说明](LICENSING.md)、[媒体文件夹](MEDIA-FOLDERS.md)和[网站组](WEBSITE-GROUPS.md)四份文档。确认[隐私说明](PRIVACY.md)与实际发布功能一致，第三方声明中引用的 `licenses/` 文件齐全。
- [ ] 确认发布流程能处理两份安装包和两份 ZIP 的共同校验清单，兼容已有的仅 ZIP 发行记录。核对正式版与预发布设置如何影响[最新版下载入口](https://github.com/canonliuliang/StealthWorkspace/releases/latest)。

### 2. 用待发布版本录制实机素材

使用全新测试库、合成数据和可公开展示的网页素材。逐帧检查网址、通知、账号、个人路径、密码和剪贴板内容。保留正式版的隐私保护设置。

- [ ] 浅色主界面或网页挑图画面 `docs/images/readme-hero-light.webp`
- [ ] 同一场景的深色画面 `docs/images/readme-hero-dark.webp`
- [ ] 已命名的收藏集或媒体库 `docs/images/readme-collection.webp`
- [ ] 网页右键加密保存 `docs/images/demo-save-to-vault.gif`
- [ ] 批量挑图并存为收藏集 `docs/images/demo-batch-collection.gif`
- [ ] 老板键隐藏与诱饵空间 `docs/images/demo-boss-key-decoy.gif`
- [ ] 文件就位后，在两份 README 的注释位置引用实机素材，替换旧图和图注。逐项检查浅色、深色、窄屏、替代文字和动图大小。保留中文 README 的自动发行标记。
- [ ] 为每份素材记录版本、提交、来源和复用权限。复核官网旧演示链接，随页面更新同步调整。

### 3. 合并与发布

- [ ] 在本机检查两份 README 的链接、Issue 表单和站点，运行发行测试。确认合并范围只包含已审核的改动。
- [ ] 取得对具体版本、完整提交及对应公网操作的明确批准后，按版本规约将审核通过的改动合并到 `main`，推送分支和对应的附注标签。在远端确认源码提交、标签指向、`LICENSE` 和 `WINDOWS-LINKING-EXCEPTION.txt`。
- [ ] 用核准的标签和提交执行发布流程。Release Notes 写三条用户可感知的变化，附实机演示图、升级注意事项、已知限制和对应版本源码入口。
- [ ] 在同一 GitHub Release 中提供 `Stealth-Setup-<版本>-win-x64.exe` 与 `Stealth-Setup-<版本>-win-arm64.exe`。
- [ ] 同时提供 `Stealth-<版本>-win-x64.zip` 与 `Stealth-<版本>-win-arm64.zip`。
- [ ] 上传一份 `SHA256SUMS.txt`，逐项覆盖上述四个程序包。重新下载，按实际文件名、大小、架构和 SHA-256 核对，测试安装、首次启动和保留数据升级。
- [ ] 实测[最新版下载入口](https://github.com/canonliuliang/StealthWorkspace/releases/latest)的实际落点和附件。若本次仅为预发布，在推广材料中写明预发布状态并链接对应发行页。

### 4. 同步公开渠道

- [ ] 按发布流程更新中文 README 的自动发行记录、更新日志和[官网](https://canonliuliang.github.io/StealthWorkspace/)。核对版本、日期、安装包和 ZIP 的架构、下载目标及校验清单。
- [ ] 同步[个人站项目页](https://liu-digital-space.pages.dev/work/stealthworkspace/)、公告和 RSS。把旧的许可说明更新为「从 RC3.0.0 起，原创源码采用 GPL-3.0-only，附 Windows 组件链接许可」，链接到已合并的两份原文。
- [ ] 从公开地址逐项核验各渠道。依照版本规约记录实际发布时间与核验结果，再同步本机版本台账，核对安装文件和「关于 Stealth」。

### 5. GitHub 社区与软件分发

- [ ] 在仓库设置中启用 Discussions，设置公告、问答、使用展示、想法四个分类。检查新建 Issue 页面及[私密安全报告入口](../SECURITY.md)。
- [ ] 更新 About。建议文案为「Windows 11 私密浏览器与本机加密媒体库。右键加密保存网页图片，退出时清理浏览记录并保留网站允许延续的登录，支持诱饵空间与老板键。」
- [ ] 保留 Topics 中的 `encrypted-storage`、`privacy-browser`、`webview2`、`winui3`，补充 `windows-11`、`privacy`、`encryption`、`encrypted-vault`、`media-library`、`boss-key`、`arm64`。
- [ ] 在 [winget-pkgs](https://github.com/microsoft/winget-pkgs) 核查建议的 PackageIdentifier `canonliuliang.Stealth` 是否可用。准备版本号、两份 Setup EXE 的固定版本下载地址和 SHA-256、安装包类型 Inno Setup、架构 x64 / ARM64、许可 GPL-3.0-only 及链接许可、官网与对应发行页地址。
- [ ] 验证 winget 清单及两种架构的安装与卸载行为，按社区要求提交并跟进审核。

### 6. 推广准备与发布

- [ ] 准备 V2EX 首发帖、阮一峰科技爱好者周刊和 HelloGitHub 投稿，以及少数派体验稿。
- [ ] 待英文 README 与对应版本实测一致后，准备 Show HN 和 Reddit 帖子。按各社区规则说明作者身份、实际用途与限制。
- [ ] 发帖前复查下载、校验和演示链接。说明普通下载与导出的明文范围、主密码恢复限制和独立安全审计现状。按各渠道确定的计划发布并跟进用户反馈。

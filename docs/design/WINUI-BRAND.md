# Stealth 的 WinUI 视觉规范

以 [品牌目录](brand/README.md) 内的最新方案为准。RC4.4.0 纳入的母版来自 `44b235d333884b8a085d2b6401a8cdc21a290605`。锁页、标签、账号、设置及其他工作区沿用产品交互，样张只用于比对标志、色彩与文字。

## 更新和校验

在仓库根目录执行 `node docs/design/brand/export.mjs` 校验素材。调整母版或资源映射后运行 `node tools/Sync-Brand.mjs --write`，再用 `node tools/Sync-Brand.mjs` 核对。纳入版本管理的是生成后的 XAML 和网页内联 SVG。桌面运行及构建无需为此安装或加载 JavaScript 运行时。

- [母版](brand/identity.js) 定义 200 × 60 横排、两套 12 级色阶和八个排版层级。
- [生成器](../../tools/Sync-Brand.mjs) 将 SVG 轮廓和位移转为 WinUI Path。用相同的字标路径生成个人与管理账号页，不向用户端下发字体文件。
- [品牌字典](../../Controls/BrandResources.xaml) 由 [App.xaml](../../App.xaml) 全局加载。窗口和对话框另引入 [面板字典](../../Controls/PanelResources.xaml)，以便原生输入和列表模板读取同一组焦点与选择色。
- 自有的网页阅读器和图片查看器保留用户选择的字体、纸张、缩放和阅读行距。普通网站内容、视频像素、原生文件选择器及系统图标保持原样。

## 组件选择

| 场合 | 资源与约束 |
| --- | --- |
| 锁页、起始页、关于 | `StealthSignatureStyle`，默认 160 × 48，四周净空 16。改尺寸时宽高比保持 10∶3，净空至少宽度的 1/10。 |
| 窄标题栏、设置行、设备示意 | `WorkspaceBrandTemplate`，只显示图标，边长至少 16。净空为边长的 1/3。已有可访问名称的父控件下，将重复标记设为 Raw。 |
| 页面、小节、弹窗标题 | `StealthPageTitleStyle`、`StealthSectionTitleStyle`、`PanelTitleStyle`。标题由 Segoe UI Variable Display 和 Noto Sans SC 组合，目标字重 600。仅全西文标题选用 Latin 样式。 |
| 正文、说明、对齐数值 | `StealthBodyStyle`、`StealthCaptionStyle`、`StealthNumbersStyle`。中文正文优先微软雅黑 UI，英文正文优先 Segoe UI Variable Text。技术标识及时间、数值列用 `StealthMonoFont`。 |
| 背景、表面、分隔线 | 使用 ThemeResource 引用 `StealthCanvasBrush`、`StealthSurfaceBrush`、`CardBackgroundFillColorDefaultBrush`、`DividerStrokeColorDefaultBrush`。 |
| 强调与操作 | `StealthBrandBrush` 搭配 `StealthBrandSubtleBrush`，实色底使用 `StealthOnBrandBrush`。首选操作沿用原生 AccentButtonStyle。危险、错误、警告遵循系统语义。 |

文本保留系统缩放和自动行高扩展，使用内容宽度及 `WorkspaceTypography.Available` 判断何时改用上下布局。屏幕 DPI 由 XAML 处理。高对比度使用 Windows 的窗口、文字和高亮色，折角镂空，装饰背景隐藏。应用图标沿用原有系统资源。

## 验收

用全新隔离数据运行 `tools/Test-WorkspaceVisuals.ps1`，逐页检查宽窗、窄窗与不同缩放下的渲染。用 `tools/Test-UI.ps1` 的 About 模式核对浅深色字标像素、放大标题、版本与诊断，Menu 模式核对弹出界面和会话清理。检查标志净空、键盘焦点、长标签换行与主题切换。系统高对比度和大字号的实机结果应与单项模拟分开记录。

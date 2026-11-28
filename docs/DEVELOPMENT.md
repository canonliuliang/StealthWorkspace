# 开发与验证

## 环境

- Windows 11 x64 或 ARM64。
- .NET SDK 10.0.401（`global.json` 固定，允许同一 feature band 的补丁更新）。目标框架为 .NET 10 LTS + Windows SDK 26100；自包含运行时固定为 10.0.15，避免旧 SDK 默认携带旧补丁。
- PowerShell 7 用于构建和核心自检脚本；随包快捷方式脚本兼容 Windows PowerShell。
- Windows App SDK 2.6.5，由 NuGet 恢复。
- UI 验证使用 [WinApp CLI](https://github.com/microsoft/WinAppCli)；网页需要 WebView2 Runtime。

```powershell
dotnet build
dotnet run
winapp ui inspect -a StealthWorkspace --interactive
```

ARM64 构建使用 `-r win-arm64 -p:Platform=ARM64`，x64 使用 `-r win-x64 -p:Platform=x64`。

## 验证层次

在这台开发机覆盖桌面使用的版本，先正常退出已打开的工作台，再从仓库运行：

```powershell
./tools/Update-Local.ps1
```

脚本将本机架构的程序发布到新的暂存目录，用隔离数据打开 WinUI 锁页并等待正常退出，再覆盖原安装目录内有变化的程序文件。更新后的目录也须通过同一启动检查；失败时恢复被改动的文件。桌面和开始菜单沿用原快捷方式名称与图标，程序旁的用户数据保持原位。已有干净候选目录可用 `-CandidateDirectory` 指定。直接向正在使用的目录执行 `dotnet publish -o` 会绕过这些检查和回滚。

`tools/Test-Core.ps1` 启动发布目录里的无界面自检，设超时，检查进程退出码以及报告中的失败计数。它覆盖加密、流式读取、密码轮换、备份恢复、地址解析、下载命名、站点数据边界和诊断日志。它不代表 XAML、网站兼容性或桌面启动已通过。

```powershell
$rid = 'win-' + [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
./tools/Build-Release.ps1 -Runtime $rid -ExpectedCommit (git rev-parse HEAD)
./tools/Test-Core.ps1 -PublishDirectory "bin/CoreValidation/$rid/publish" -OutputPath "artifacts/core-$([guid]::NewGuid()).txt"
```

交互烟测必须使用新建的独立测试数据目录；不要把真实保险箱传给 `--data-root`，不要在真实数据上运行诊断 fixture。普通 UI 验证可使用 WinApp CLI 的 inspect / invoke / set-value / screenshot。锁定、导入、下载、切图、休眠、崩溃恢复和关闭会话需要实际交互复核。系统安全提示不应被自动绕过。

## 可复现 UI 与性能检查

`Test-UI.ps1` 新建独立数据目录，检查结果标记、清理状态及进程退出码。默认成功后保留报告并清理本次创建的合成数据。失败、显式指定输出路径或使用 `-KeepFixtureData` 时保留现场。前台交互测试应单独使用桌面。开发诊断使用 Debug 构建，用户收到的 Release 只开放隔离锁页启动检查。

```powershell
$debug = (Join-Path (Get-Location) 'artifacts/ui-debug')
dotnet build -c Debug -o "$debug/"
./tools/Test-UI.ps1 -AppDirectory $debug -Mode About
./tools/Test-UI.ps1 -AppDirectory $debug -Mode Resources
./tools/Test-UI.ps1 -AppDirectory $debug -Mode Privacy
./tools/Test-UI.ps1 -AppDirectory $debug -Mode Soak -SoakMinutes 3
./tools/Measure-VaultContention.ps1 -AppDirectory $debug -OutputPath artifacts/contention-new.json
./tools/Test-DiagnosticIsolation.ps1 -AppDirectory $debug -OutputDirectory artifacts/isolation-new
```

渲染检查需要应用保持前台，使用本地合成网页。建议、锁争用及列表通知的测量不能等同于任意网页的帧率。`--ui-smoke` 还支持 `--ui-width`、`--ui-height` 和 `--ui-theme`；这些选项不会修改真实用户设置。

## 原生动效

按钮、列表项、菜单、弹窗、滚动和分类选择沿用 WinUI 控件模板处理指针、键盘和触摸。自定义内容通过 `Services/UiMotion.cs` 在合成线程上改变透明度和布局后的位移。退场为 83 毫秒，局部入场为 167 毫秒，顶层页面入场为 250 毫秒。[微软 Fluent 时长与缓动指引](https://learn.microsoft.com/en-us/windows/apps/design/motion/timing-and-easing)

- `SetVisible` 适合空态、进度和行内反馈。同一个可见状态的重复更新会跳过动画。
- `SetOverlayVisible` 适合用户主动关闭的浮层。再次打开会取消待完成的退场。导航、锁定和销毁使用立即隐藏。
- `Reveal` 用于实际换入的新内容。浏览器和播放器的页面入场只作用于工具栏，内容切换后立即释放旧的私密画面。需要用户确认的操作通过 `WorkspaceDialogs.ShowAsync` 等待原生对话框。

`Test-UI.ps1 -Mode Experience -ReducedMotion` 可以使用独立数据检查关闭自定义动效后的结果。生产运行读取 Windows 的动画设置。体验测试还覆盖快速切图、通知重新打开以及加载指示条显隐前后的浏览器视口尺寸。

## 目录

| 目录 | 内容 |
| --- | --- |
| `Controls` | WebView 容器、地址栏与浏览器交互 |
| `Pages` | 浏览器、媒体、播放器、设置与清理页面 |
| `Services` | 保险箱、加密、备份、路径、日志和回归检查 |
| `Assets` | 图标与按需注入的网页图片阅读器 |
| `tools` | 构建、校验、快捷方式与本地更新工具 |
| `website` | 无框架静态官网，独立于桌面运行时 |

## 发布

提交前检查 `git diff --cached`，不要提交保险箱、会话目录、网络记录、日志转储或本机路径。自动构建在 Windows x64/ARM64 分别发布并运行核心自检。发布 ZIP 从全新的目录生成，不复用本机正在使用的 publish 文件夹；包含运行时、安装说明、快捷方式脚本、版本和 SHA-256 清单。

普通 CI 仅编译和测试原生 x64 / ARM64。完成本地更新、部署、附注标签和经所有者核准的公开发行遵循[版本规约](../VERSIONING.md)。目前发布包未使用受信任的发布者证书签名。

官网：运行 `node tools/site.mjs build`，产物位于 `website/dist`；运行 `node tools/site.mjs serve` 在 `http://127.0.0.1:4173` 预览。`node tools/site.mjs check` 校验页面引用与必需内容。GitHub Pages 使用独立最小权限工作流。

官网只从已公开的版本台账生成下载入口。专用发布工作流在授权后核对公开双架构 ZIP 的实际字节、程序架构和源码提交，再更新各发布渠道。重跑保留已公开附件。[安装包验证](../tools/Test-ReleaseAssets.ps1) · [异常包用例](../tools/Test-ReleaseAssetFixtures.ps1)

使用 `./tools/Test-UI.ps1 -AppDirectory <解压目录> -Mode Web -Url <公开测试网址>` 可检查真实 WebView2 访问。保持测试窗口在前台。脚本核对成功的 HTTP 导航、文档加载状态以及退出清理，把当前样本写到 `navigation.json`。建议仅使用可公开的页面，保留网站标题与资源计数的诊断报告应先审阅再分享。

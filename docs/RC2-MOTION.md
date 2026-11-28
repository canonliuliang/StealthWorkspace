# RC2 浏览器动效与微交互审查

## 日常操作中的变化

查找网页时继续缩放，缩放条会在查找栏下方出现。两组按钮均可操作，正文视口高度保持稳定。关闭网页资源面板时，扫描立即停止，键盘焦点立即返回入口。可在面板退场时再次打开，旧面板随后释放，新的选择器继续响应。锁定、切换来源网页或结束会话会立即移除旧面板。

同一状态的连续更新共用正在执行的过渡。下载进度、搜索结果数量和弹窗的重复打开请求不会让整块文字反复闪烁。一级页面切换采用短淡入，文件夹和媒体前后翻页保留方向，标签切换直接显示所选页面。

## 实现与选择依据

`Services/UiMotion.cs` 集中管理 WinUI 显隐、平移、曲线、中断和完成通知。短状态反馈为 83 ms，页面淡入和方向切换为 167 ms，侧栏进入和退出分别为 250、167 ms。入场减速，退场加速。横向文件夹移动 12 DIP，侧栏最多 20 DIP，垂直浮层 8 DIP。仅在需要位移时启动 Translation；同一合成器复用淡入和方向动画模板，网页图片阅读器从宿主获取相同的时长与曲线。选用这些值时参考了 Windows 的标准时长及 Fluent 的按层级区分过渡原则。[Windows 时长与缓动](https://learn.microsoft.com/en-us/windows/apps/design/motion/timing-and-easing) · [Fluent 2 动效](https://fluent2.microsoft.design/motion)

网页、视频和拖动目标的位置由原生布局决定。持续动画限于有实际工作的进度控件。帧间隔采样仅在隔离诊断期间启用，并在结束时解除订阅。实现过程中使用 WinApp CLI 的 WinUI Gallery Composition 示例核对合成器与 XAML 的交界，参考 WinUI design、UI testing 的控件优先与指定测试窗口截图做法。[WinUI 动画性能指南](https://learn.microsoft.com/en-us/windows/apps/develop/performance/optimize-animations-and-media) · [WinUI Gallery](https://github.com/microsoft/WinUI-Gallery) · [Microsoft WinUI 开发工具](https://github.com/microsoft/WinAppCli/tree/main/plugins/winui)

Windows Terminal 让 TabView 处理选择、拖动及关闭按钮的原生状态。这里保留相同的责任划分，减少自定义拖动循环、重复位移及整页闪烁。键盘用户仍可通过原生焦点与快捷键完成相同动作。[Windows Terminal 标签实现](https://github.com/microsoft/terminal/blob/main/src/cascadia/TerminalApp/TerminalPage.cpp) · [WinUI TabView 键盘行为](https://learn.microsoft.com/en-us/windows/apps/develop/ui/controls/tab-view)

## 动效清单

| 入口和操作 | 反馈与中断行为 |
| --- | --- |
| 按钮悬停、按下、释放与离开 | WinUI 的 PointerOver、Pressed、Disabled 和键盘焦点提供状态反馈。使用者随时可以离开当前按钮，无须等候另一层缩放。 |
| 创建、选择、关闭和重排标签 | 选中态、关闭按钮和拖动提示由 TabView 模板控制。后台打开不移动焦点。切换现有标签直接恢复网页；新建空白页只在初次聚焦时短淡入。 |
| 地址栏、联想和键盘导航 | 建议列表即时更新，输入与光标有优先权。上下键、Enter 及 Esc 沿用输入控件和原生浮层。 |
| 页内查找与缩放 | 两个反馈层从上方出现。再次打开会反向接续，关闭查找恢复网页焦点。同时打开时缩放控件避开查找栏的实际高度。 |
| 收藏夹、文件夹与资源筛选 | 右侧栏从右方出现，紧凑窗口的资源面板从下方出现。文件夹进、退各有方向。用户拖动窗口跨断点时取消旧方向的剩余位移，一次设置最终停靠位置。 |
| 历史、下载、标签搜索 | 命令浮层使用原生 Flyout。筛选后直接更新列表，只有进入空状态时发生短反馈，连续输入保持稳定。下载回执可在退场中重新打开。 |
| 右键菜单、原生对话框 | WebView2、MenuFlyout 与 ContentDialog 负责弹出、取消和焦点循环。重复请求活动对话框时保留已输入内容并播报消息。 |
| 隐私分区和锁定 | 分区进入、退出有相反方向，离场元素立即停止命中。锁定遮罩、密码清理与被打断的导出不等待动效完成。 |
| 密码输入、校验与错误 | 原生输入和按钮立即响应，Busy 指示、错误消息、焦点回到目标字段分别表达状态。解锁完成进入新工作区。错误不会触发整张表单抖动。 |
| 设置与不同页面 | 一级页面淡入。搜索设置逐项筛选，结果数首次出现时淡入。折叠用 Expander 的原生展开状态。 |
| 列表新增、删除及虚拟化 | 批量选择和结果立即生效，逐项更新不逐行排队播放。媒体缩略图准备好时淡入，离开页面终止旧预览任务。 |
| 网页/保险箱图片和播放器 | 前后切图保留方向，手动平移、缩放跟随输入。播放器页面转场只作用于界面控件，网页阅读器同步系统减少动画偏好。 |
| 加载、停止、错误与重试 | 页面加载条覆盖在既有视口上。状态和错误由文字、图标及可访问通知同时表达，同一弹层内的进度变化保留当前视觉位置。 |
| 多窗口、DPI 与重设大小 | 窗口移动、Windows Snap 和缩放由系统控制。界面浮层按 DIP 布局及当前可用区域重新定位；不对每个大小变化启动宽高动画。 |

每次动画记录目标、原始命中设置与完成通知。反向指令从当前合成状态接续；过期的完成回调无法隐藏已重新打开的内容。元素卸载即解绑回调。禁用系统动画时按最终状态完成；Windows 10 2004 及后续版本订阅系统偏好变化并可结束正在运行的过渡，较早的受支持版本在下一次操作时读取当前偏好。

## 验证范围

Motion 专项通过原生资源入口与关闭按钮、WinUI 浮层、实际 WebView2 和仅回环页面复验。它检查查找与缩放的物理布局、网页视口稳定、侧栏退出与反开、来源失效后内容立即移除、连续 32 次相同请求共享一次过渡，以及关闭后的命中和最终可见性。诊断用指定的测试 HWND 截图。可选截图期间仅允许本次隔离回环页面，结束后恢复测试窗口的截屏保护。

```powershell
$app = 'bin/Debug/net10.0-windows10.0.26100.0/win-arm64'
./tools/Test-UI.ps1 -Mode Motion -AppDirectory $app -CaptureMotionWindow
./tools/Test-UI.ps1 -Mode Motion -AppDirectory $app -Width 600 -Height 660 -Theme Light -ReducedMotion -CaptureMotionWindow
```

在同一窗口反复切换缩放与下载提示 16 轮，同时采集 XAML 的 UI 线程 Rendering 回调和 WebView2 的 requestAnimationFrame。分位按各组样本排序得到。两类回调都无法测出显示器最终呈现的帧数。减少动效测试关闭本应用自定义过渡，Windows 的全局设置保持原值。本轮未实测早期 Windows 10、真实高刷新屏、触笔设备或在系统设置里切换动画的瞬间。

## 本机两轮实窗复验

本轮以 Windows ARM64、200% 显示缩放运行。每次创建新的测试保险箱与浏览器会话。下表记录 16 轮浮层切换中的回调间隔，单位为毫秒。

| 窗口与模式 | XAML 样本 | XAML P50 / P95 | XAML 超过 33.5 ms | 网页样本 | 网页 P50 / P95 | 网页超过 33.5 ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1100 × 740 DIP，深色，标准动效 | 145 | 16.61 / 21.39 | 4 | 120 | 16.70 / 17.60 | 1 |
| 600 × 660 DIP，浅色，减少动效 | 137 | 16.68 / 17.75 | 0 | 120 | 16.70 / 16.80 | 0 |

两轮均通过即时失效、退出途中重开、重复更新、视口高度及命中范围检查。网页阅读器内通过 WebView2 模拟媒体偏好改变，在动画暂停于中途时启用减少动效，验证动画完成且按 Esc 同步关闭阅读器。两轮窗口宽度及主题不同，不能用其差值估计关闭动效带来的性能收益。

第一轮截图发现，深色模式下的透明查找栏会被浅色网页衬底冲淡，按钮间也有多余留白。调整不透明主题背景和间距后再次截取两种窗口，确认输入框、四个操作按钮均可辨认，缩放条和查找栏各自占用独立区域。两轮的截图、帧样本摘要和清理结果分别保存在 `artifacts/ui-tests/motion-final-wide-dark-9a0ffef7ab2641018d54cdde260b7dbd/` 与 `artifacts/ui-tests/motion-final-narrow-light-reduced-985023e665df4aa2a9b3e25f2ba697f8/`。

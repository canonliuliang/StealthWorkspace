# Stealth 本机无障碍接口 v1

RC3.0.0 增加 `inventory`。需要知道「保险箱里有哪些收藏」时，解锁后直接发送 `{"action":"inventory"}`。它会打开原生收藏面板，遍历所有层级和虚拟化分页，返回当前空间的链接和文件夹，并恢复原来的视图范围和搜索词。收藏中途变化会返回 `collection_changed`，此时可重新读取。该操作随条目数增加而耗时，交互式浏览可以继续使用分页的 `list`。

`list` 读取当前文件夹或筛选结果。`total` 是当前视图条目数，`libraryTotal` 是本空间的链接与文件夹总数，`emptyReason` 分别以 `empty_folder`、`no_matches` 和 `empty_library` 表示空目录、搜索无匹配和整库为空。锁页和未加载的界面不返回成功的空清单。没有本机工具执行能力的聊天客户端需要使用 Windows 上的工具桥接。

用 Windows 原生 UIA 客户端时，`AllLevels` 采用 Toggle 模式，`Rows` 中的条目采用 ListItem 类型，`Count` 在列表更新时发送礼貌通知。标签通过 `BrowserTab.<会话内标识>` 和 SelectionItem 模式定位，名称与网页标题同步。网页与宿主控件分属不同 UIA 提供程序。[Microsoft UIA 虚拟化说明](https://learn.microsoft.com/windows/win32/winauto/uiauto-implementingitemcontainer)

用外部 UIA 客户端复现过一种具体故障。打开网页后，客户端能读到收藏按钮的展开状态，却可能枚举不到同级的原生收藏面板。RC3.0.0 调整了 WebView2 与宿主面板的 UIA 枚举顺序。开发者可用 `tools/Test-AgentAccess.ps1` 在隔离空间复测网页加载前后、同名条目、嵌套目录及锁定后的访问。某次远端 Agent 报空的具体原因仍需结合当时的请求和返回值判断。

从 RC2.1.0 开始，Windows 读屏器、桌面自动化工具和具有本机工具执行能力的 Agent 可以操作 Stealth 的锁页、地址栏与收藏夹。程序使用 Windows UI Automation（UIA）公开原生控件。安装目录中的 `StealthAgent.ps1` 将常用操作封装为 JSON 请求，支持已运行的 Stealth 主窗口。

## 接入一个桌面 Agent

在同一 Windows 登录会话内启动 Stealth，保持窗口可见。首次使用时由所有者在界面中创建保险箱。让 Agent 的本机工具运行 PowerShell 7.2 或更高版本，使用安装目录中的脚本和目标进程 PID。Grok 等聊天客户端需要能调用这台电脑上的工具。Stealth 不会向聊天服务发送密码或收藏。

```powershell
# 在实际安装目录打开 PowerShell 7
$exe = (Resolve-Path './StealthWorkspace.exe').Path
$app = Get-Process -Name StealthWorkspace | Where-Object Path -eq $exe
$target = @{ ProcessId = $app.Id; ExecutablePath = $exe }
function Invoke-Stealth($request) {
    $reply = (& ./StealthAgent.ps1 @target -Request $request) | ConvertFrom-Json
    if (!$reply.ok) { throw $reply.error }
    $reply.result
}

Invoke-Stealth @{action='status'}
$secret = Read-Host '保险箱访问密码' -AsSecureString
try { Invoke-Stealth @{action='unlock'; password=$secret} } finally { $secret.Dispose() }

Invoke-Stealth @{action='createFolder'; name='待读'; parent='Root'}
$page = Invoke-Stealth @{action='list'; query='待读'; page='first'}
$folders = @($page.items | Where-Object kind -eq 'folder')
if ($folders.Count -ne 1) { throw '请根据条目路径选定目标文件夹' }
$folderId = $folders[0].id
Invoke-Stealth @{action='addBookmark'; name='Windows 无障碍文档'; url='https://learn.microsoft.com/windows/apps/design/accessibility/'; parent=$folderId}
$page = Invoke-Stealth @{action='list'; query='Windows 无障碍文档'}
$links = @($page.items | Where-Object url -eq 'https://learn.microsoft.com/windows/apps/design/accessibility/')
if ($links.Count -ne 1) { throw '请根据条目路径选定目标收藏' }
Invoke-Stealth @{action='edit'; id=$links[0].id; name='Windows 无障碍设计'; parent='Root'}
Invoke-Stealth @{action='open'; url='https://learn.microsoft.com/windows/apps/design/accessibility/'}
Invoke-Stealth @{action='lock'}
```

## JSON 调用约定

每个进程处理一个请求。宿主以参数数组启动 `pwsh -NoProfile -NonInteractive -File <安装目录>\StealthAgent.ps1 -ProcessId <PID>`，通过重定向的标准输入写一行 UTF-8 JSON 并关闭输入，从标准输出读取一行 UTF-8 JSON。脚本默认校验 PID 的映像路径等于脚本旁的 `StealthWorkspace.exe`。开发时可用 `-ExecutablePath` 显式指定待验证的构建。上例的 `-Request` 供同一 PowerShell 进程直接传对象。

成功时退出码为 0，回执形如 `{"v":1,"ok":true,"result":{"state":"locked"}}`。失败时退出码为 1，回执形如 `{"v":1,"ok":false,"error":"locked"}`。动作名和条目标识区分大小写。对一个窗口按顺序发送请求，收到回执后再继续。

| action | 参数 | 结果与作用 |
| --- | --- | --- |
| `status` | 无 | 返回 `locked`、`unlocked`、`setup` 或 `unavailable`。|
| `unlock` | `password` | 填写受保护的密码框并提交一次，等待工作区出现。PowerShell 进程内也可传 `SecureString`。|
| `open` | `url` | 在主窗口当前标签提交完整 HTTP 或 HTTPS 网址。`submitted` 表示已提交导航，加载结果由网页和网络决定。|
| `list` | 可选 `query`、`page` | 打开收藏侧栏，返回当前可见条目。`query` 为全库搜索，空串清除搜索，省略保留当前筛选。`page` 可取 `first`、`next`、`previous`。|
| `enter` / `up` | `enter` 需要可见文件夹 `id` | 进入文件夹或返回上级，返回当前页。在搜索结果中执行 `up` 会先清除筛选。|
| `openBookmark` | 可见链接 `id` | 激活原生收藏行，遵循应用设置中的打开位置和新标签前后台偏好。|
| `createFolder` | `name`，可选 `parent` | 在当前文件夹或指定目标中新建文件夹。|
| `addBookmark` | `name`、`url`，可选 `parent` | 添加链接并等待加密收藏库写入结果。|
| `edit` | 可见条目 `id`，以及 `name`、`parent` 或链接的 `url` | 一次保存改名、移动或地址更新。`parent` 使用 `Root` 或列表给出的文件夹 ID。|
| `lock` | 无 | 通过主窗口锁定当前工作区及子窗口，等待锁页出现。|

列表结果含当前文件夹 `folder`、已应用的 `query`、匹配总数 `total`、界面显示的 `totalLabel`、`hasPrevious`、`hasNext` 和 `items`。每项有 `id`、`kind`、`label` 和从 1 开始的 `position`，普通链接另有 `url`。名称相同的结果可通过类型、父级路径、网址和 ID 区分。扫描大列表时先读 `first`，在 `hasNext` 为真时继续 `next`，按 ID 去除视口边缘重复的行。条目移出视口后可缩小搜索范围重新定位。链接 ID 在当前条目生命期内有效，编辑成功或重新解锁后应重新列举。文件夹 ID 可用于选择屏幕外的移动目标。

## 凭据与错误处理

让本机工具从所有者提供的凭据或密码管理器中取值，在进程内或子进程标准输入传入。避免将密码放进命令行、命令历史、聊天记录或请求日志。工具只对映像路径、进程、原生 XAML 框架和 `IsPassword` 符合预期的密码框写值。密码错误、已有冷却和诱饵密码均遵循锁页逻辑。锁定后收藏与地址控件被移出工作区。诱饵密码只解锁其对应的临时收藏。已经解锁的可见界面可以由同桌面中具备 UIA 访问权限的程序操作。

RC3.9.0 的密码框保持隐藏输入。创建和更换主密码、诱饵密码时至少需要 15 个 Unicode 码点，空格可用于组成长口令。已有保险箱与恢复的旧保险箱仍按原密码解锁。读屏器可以辨认密码框、读取标签和操作按钮，应用从名称、帮助、状态、Value 和 Text 中屏蔽所输入的明文，也移除了随输入变化的精确长度提示。

按钮、回车以及辅助工具提交的解锁都经过保险箱服务。前两次失败允许立即更正。连续失败第 3 至 10 次依次进入 5、15、30、60、120、300、900 和 3600 秒等待，此后每次失败维持一小时。应用在密码校验前持久记录本次尝试，重启后仍有效。冷却期间，即便密码正确也会被拒绝。主密码正确后清零。诱饵密码正确后保留原来的失败记录，正常使用诱饵不会增加计数。更换已有诱饵密码时，也要通过同一等待策略验证旧密码。

脚本沿用 v1 回执。一次提交触发冷却时，调用方收到 `unlock_failed`。冷却期间界面显示剩余秒数，密码框和解锁按钮的 `IsEnabled` 均为假，此时新的解锁调用返回 `busy`。`busy` 也表示正在校验等暂时不可用状态。恢复输入后，可按所有者指示提交一次凭据。

上述等待只约束经过应用服务的在线校验。具备同一 Windows 账户和桌面访问权限的软件可以操作已解锁窗口。进程内存、键盘输入、本地程序及可回滚的数据快照还依赖操作系统和账户隔离。换机迁移包可以离线打开，其保护依赖迁移口令强度和包自身的密码派生与加密。RC3.10.0 要求在主空间设置中重新验证主密码后才能发起重置。锁页只允许在已经授权的重置中断后，输入原主密码继续处理已确认的文件。Windows 锁屏、会话断开、睡眠、窗口最小化和老板键应急隐藏也会锁定保险箱。返回窗口须重新验证密码。[Windows UIA 对受保护编辑框的要求](https://learn.microsoft.com/windows/win32/winauto/uiauto-supporteditcontroltype)

| 错误码 | 调用方处理 |
| --- | --- |
| `locked` / `setup` / `unlocked` | 重新读取状态。已有保险箱接受解锁，首次设置需要所有者完成。|
| `unlock_failed` / `busy` | 校验失败时检查锁页提示。密码控件暂时禁用或另一条工具请求正在处理时，等待其结束。|
| `wrong_process` / `unavailable` | 核对 PID、安装路径、桌面会话、窗口可见性以及弹窗。|
| `invalid_request` / `invalid_destination` | 检查动作、字段或目录层级。名称最长 200 个字符，网址须为无内嵌登录信息的 HTTP(S) 绝对地址。|
| `not_found` | 重新列举可见项并取得当前 ID。|
| `editor_busy` / `save_failed` | 侧栏已有编辑表单，或保存遇到重名、并发修改或存储错误。查看表单底部反馈，处理或取消后继续。|
| `timeout` / `outcome_unknown` | 重新检查状态和收藏内容，再决定是否重试。写操作超时可能已经落盘。|

## 直接操作 Windows UI Automation

按目标窗口 HWND、原生框架 `XAML`、控件类型和精确的 `AutomationId` 查找。多窗口时先用 `winapp ui list-windows -a <PID>` 选择窗口。下列选择器适用于该窗口当前可见的标签或表单。打开浏览器、展开侧栏及保存后都应重新查找控件。

| 场景 | AutomationId | UIA 模式 |
| --- | --- | --- |
| 解锁、重新上锁 | `UnlockPasswordBox`、`UnlockButton`、`LockWorkspace` | 密码框 `IsPassword=true`，用 `Value.SetValue` 写入。两个按钮使用 `Invoke`。|
| 浏览与地址 | `Nav.browser`、`BrowserAddressInput`、`OpenAddress` | 选择浏览器导航项，设置编辑框 `Value`，再 `Invoke` 转到该地址。|
| 收藏侧栏 | `ManageBarBookmarks`、`Filter`、`Rows`、`Up` | 展开侧栏，设置筛选，读取列表子项、滚动或返回上一级。`Count.ItemStatus` 是已应用的查询。|
| 条目与编辑 | `BookmarkFolder.<id>`、`BookmarkLink.<id>`、`Edit.<行 ID>` | `Invoke` 行打开，`Invoke` 铅笔按钮编辑。键盘也可选中行并按 F2。|
| 编辑器 | `Create`、`AddLink`、`EntryName`、`Address`、`ParentFolder`、`Save`、`CancelBookmarkEdit` | 设置字段后保存。目标框支持原生展开与选择。对 `ParentFolder` 调用 `Value.SetValue`，传入 `Destination.Root` 或 `Destination.BookmarkFolder.<id>`，也能选中屏幕外的目标。`ItemStatus` 返回已选目标。|
| 写入回执 | `Feedback` | `Name` 给出可读消息。`ItemStatus=success` 表示已完成，`message` 表示需查看反馈。|

以下命令检查当前主窗口并打开收藏夹。

```powershell
winapp ui inspect -a $app.Id --interactive --hide-offscreen
winapp ui invoke ManageBarBookmarks -a $app.Id --type Button
winapp ui inspect Rows -a $app.Id --type List --depth 4 --json
```

接口通过可见的原生界面工作，应用沿用现有保险箱和浏览器会话。网页 DOM、网站登录凭据、Cookie 和媒体解密不属于这组接口。Windows 客户端也可以直接使用系统 UIA 库实现相同操作。[Microsoft Windows UI Automation](https://learn.microsoft.com/windows/apps/dev-tools/winapp-cli/ui-automation)

## 从源码复验

在 Windows 项目目录执行下列命令。验收脚本在全新目录里创建一次性的主密码、诱饵密码和回环网页，驱动真实 WinUI 窗口，结果保存在 `agent-results.txt`。覆盖项包括五个原生密码输入框的受保护标记和明文读回检查、固定冷却期间的已知凭据拒绝与到期后的恢复、重锁后的访问、分页和标准输入输出协议。

```powershell
dotnet build
$rid = 'win-' + [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
./tools/Test-AgentAccess.ps1 -AppDirectory "bin/Debug/net10.0-windows10.0.26100.0/$rid" -OutputDirectory "artifacts/agent-$([guid]::NewGuid())"
```

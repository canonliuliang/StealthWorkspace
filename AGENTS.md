# Working on this app

## 每个任务从这里开始

先读 [版本规约](VERSIONING.md) 和 [更新日志](CHANGELOG.md)，在本次实际工作树执行以下命令。把产品版本、发布状态、最近公开版、分支、完整 HEAD 和并行变更作为本次开发基线。

```powershell
./tools/Version.ps1 -Action Show | ConvertTo-Json -Depth 8
git status --short --branch
git worktree list
git tag --list 'RC*' --sort=-version:refname
```

- 每项独立完成的修改增加一个产品版本。修复和小改递增修订号，重要新增递增次版本，代际变化递增主版本。讨论、评审、重复编译、同一需求中的子任务共用原编号。
- 并行任务按实际集成顺序分配版本。子 Agent 在分工文件或轻量工作树内开发，由集成人使用 `Version.ps1 -Action Prepare` 一次领号。出现旧 HEAD、已占编号或未完成预约时，核对责任人与工作树，合入最新已完成版本后重新回归。保留他人的本地改动。
- 完成开发后更新当版 CHANGELOG，提交相关源码、构建并核对清单，做基础与专项回归。用安全更新脚本部署到本机，检查实际启动的 EXE 和「关于」，再用 `Complete-Version.ps1` 创建本地附注标签。失败的候选保留证据，修正后仍使用本次预约。
- 本地提交和标签允许自动创建。任何公网推送、发行或渠道写入都需要所有者明确批准具体版本和提交。交给用户体验的本地版本显示裸 RC 编号；公开流程由 [版本规约](VERSIONING.md) 管理。
- 使用全新的隔离数据目录做回归。真实使用中的保险箱、会话、配置和其他工作的进程优先保护。保留最近三个成功公开版本的双架构 ZIP 与校验，以及最新有效本地构建。先用 `WorkspaceStorage.ps1 -Mode Plan` 核实可再生文件，再清理。禁止整项目复制、重写历史和强制推送。

## Stealth 界面设计

- 新增或改动自有界面时以 [品牌规范](docs/design/brand/README.md) 和 [WinUI 实施说明](docs/design/WINUI-BRAND.md) 为准。标志、色阶和排版参数取自 `docs/design/brand/identity.js`。品牌样张仅用于核对素材，不规定页面布局。
- 复用全局语义资源和文字样式，正式字标直接使用矢量组合。用 `node tools/Sync-Brand.mjs` 检查资源是否同步。检查浅色、深色、系统对比度、放大文字、窄窗和不同 DPI 下的真实界面。

This is a WinUI 3 app built with the
[Windows App SDK](https://learn.microsoft.com/windows/apps/windows-app-sdk/).

## Use the WinApp CLI

The [WinApp CLI](https://github.com/microsoft/WinAppCli) handles the
Windows-specific parts of app development. Install it with:

```powershell
winget install Microsoft.winappcli --source winget
```

A sample of the commands it provides:

| Command | Use it to |
|---------|-----------|
| `winapp run` | Build and launch the app with full MSIX package identity |
| `winapp find-ui "<query>"` | Find a working WinUI code example before writing a control from scratch |
| `winapp ui inspect -a <app>` | Inspect the running app's UI element tree |
| `winapp ui invoke\|set-value\|send-keys` | Drive the UI to verify a change works |
| `winapp ui screenshot -a <app>` | Capture the window as a PNG |
| `winapp manifest` | Create and modify `Package.appxmanifest` |
| `winapp package` / `winapp sign` | Build and code-sign an MSIX for distribution |
| `winapp cert` | Create a development signing certificate |

Prefer these over hand-rolled scripts for packaging, signing, and UI verification.

## Development workflow

1. From the project directory, run `dotnet build` and fix any build errors.
2. Launch with `dotnet run`. Keep the app running and use another terminal
   for UI verification.
3. Run `winapp ui inspect -a <app> --interactive`, replacing `<app>` with
   the app's process name or PID. Use the reported selectors with
   `winapp ui invoke` or `winapp ui set-value` to exercise the changed UI,
   then inspect again to confirm the expected result. For visual changes,
   capture a screenshot with `winapp ui screenshot -a <app> -o screenshot.png`.

## Discovering commands

The list above is only a sample. Every command documents itself — check the
help before guessing at syntax:

```powershell
winapp --help
winapp <command> --help
winapp --cli-schema      # full command tree as JSON, for tooling
```

## WinUI skills

The [WinUI plugin](https://github.com/microsoft/WinAppCli/tree/main/plugins/winui)
provides skills for design, development, UI testing, and packaging.
Install it for GitHub Copilot CLI with:

```powershell
copilot plugin marketplace add microsoft/WinAppCli
copilot plugin install winui@winappcli
```

For Claude Code or Codex, follow the
[installation instructions](https://github.com/microsoft/WinAppCli#-using-with-ai-coding-agents).

## User collaboration preference

Work directly with the user on this project. Do not coordinate with Antigravity or
prepare Antigravity handoff reports unless the user explicitly asks again.
When updating launch shortcuts, verify actual app launch as well as shortcut paths;
do not treat the existence of a shortcut file as proof that its icon is visible.

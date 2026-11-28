# 版本与发布

根目录 `version.json` 保存当前产品编号、发布状态和最近公开发行记录。开发前运行 `./tools/Version.ps1 -Action Show | ConvertTo-Json -Depth 8`，同时查看 `git status --short --branch` 和 `git worktree list`。历史 R 标签、旧安装包名称与当时的截图保留原貌。新体系从 RC1.0.0 开始。

| 标识 | 数据来源与用途 |
| --- | --- |
| `RC主.次.修订` | 每次独立完成的产品更新对应一个不可复用的本地附注标签 |
| `local` / `published` | 本地显示裸编号；同一已批准公开版本显示 `RC… (Preview)` |
| Git commit | 标签锁定用户体验过的准确源码，变更功能须重新领号 |
| build ID / UTC | 每次实际编译生成新编号及真实时间，随程序内嵌，同时出现在包内 `build-manifest.json`。复制、部署或 `publish --no-build` 继承原构建 |
| 公开记录 | 真实 GitHub 发布时间、tag、源码提交及 GitHub、官网、个人介绍、新闻、RSS 的逐项状态 |

## 分配与本地完成

小修、交互细节或局部优化使用 Patch，例如 RC1.2.99 → RC1.2.100。重要功能、较大的体验或性能改进使用 Minor，例如 RC1.2.100 → RC1.3.0。产品代际升级或核心架构改造使用 Major，例如 RC1.3.2 → RC2.0.0。各段为独立非负整数。Windows 纯数字元数据采用 `主.次.(修订 div 65535).(修订 mod 65535)`，映射超出平台和工具支持范围时构建报告错误。

在同一任务内可以反复编译、验证和修正。讨论与无代码变化的审查不领号。并行的独立任务先整合最新已完成的基线，最后由一个集成人确认变更规模并执行以下步骤。

```powershell
$base = git rev-parse HEAD
$previous = (./tools/Version.ps1).productVersion
$target = (./tools/Version.ps1 -Action Prepare -Bump Patch -ExpectedHead $base -ExpectedVersion $previous).productVersion
dotnet build
```

领号工具在共用 Git 目录使用独占锁与跨工作树预约。它要求最新已完成标签是当前分支的祖先，检查原编号、HEAD 与占用状态，同时把新版本改回 local，保留最近公开版。重读 HEAD 后再合并，避免覆盖其他任务。要撤销尚未提交、尚未打标且仍归当前分支所有的预约，可使用 `-Action Abandon -ExpectedHead $base -ExpectedVersion $target`。已修改的版本元数据会受到保护。

在 CHANGELOG 增加以产品编号和完成日期为题的小节，记录真实功能、修复及验证。状态标记采用 `<!-- release-status:RC主.次.修订 -->`，下一行写「未公开发布。」。提交与本任务相关的明确路径后，对干净提交打包并执行本机回归。

```powershell
$sha = git rev-parse HEAD
$rid = 'win-' + [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
./tools/Build-Release.ps1 -Runtime $rid -ExpectedCommit $sha
$package = "artifacts/local-builds/$target/$rid"
./tools/Update-Local.ps1 -CandidateDirectory "$package/app" -SkipShortcuts
# 核对实际本机锁页 / 设置 → 关于，并传入本次真实桌面回归报告
./tools/Complete-Version.ps1 -Version $target -ExpectedCommit $sha -PackageDirectory $package -UiReport $uiReport
git show --no-patch $target
```

打包器使用新的暂存目录、锁定的依赖和同基线的优化验证构建。最终标签记录完成 UTC、构建 ID、ZIP 的 SHA-256、核心测试结果及桌面报告摘要。编译或验证失败的候选不建立完成标签。用户继续提出新的独立修正时，再按实际集成顺序领号。

涉及性能的更新按 [本机性能验收](docs/PERFORMANCE.md) 比较相同架构的上一版和候选构建，并保留逐次测量及专项回归报告。

## 公开发行

1. 用户实际核验本机程序并明确批准 **指定的 RC 编号与完整 Git 提交**，再将核验过的源码和该附注标签正常推送至 GitHub。把审核后新增的功能作为下一次独立更新。普通推送、标签推送和 CI 编译不会发布。运行 `node tools/publication.mjs plan --version $target --commit $sha` 可在离线状态预演完整路径。
公开名称可以与已验收的本地编号不同。发行工具按附注标签和完整源码提交共同匹配 `tools/Version.PublicNames.json`。原 RC2.0.0 对外显示为 **1.1.0 (Preview)**，覆盖上一次公开发布后完成的换机迁移、标签组、媒体和浏览器改进。原 Git 标签、下载文件名和 Windows 数字文件版本继续用于追溯与排序。

2. 从 main 手工运行 **Publish an approved desktop release**，填写版本、SHA 与 `PUBLISH <版本>@<完整SHA>`。工作流验证实际远端标签和主分支祖先。首次建立 GitHub 公开发行记录取得真实 published_at，随后从同一标签、该日期和发布状态快照原生构建、测试两个架构。发行记录在附件就绪前可能暂时只有说明。
3. 核验 ZIP 的实际架构、程序身份、内嵌清单与 SHA，然后上传缺少的文件。已有 ZIP 始终沿用原始字节，最后上传双架构校验清单并重新下载核对。README、更新日志、官网下载页与个人站分别更新并检查实网响应。已签发的版本保持原代码。
4. 个人站可配置仅限该仓库的 `PERSONAL_SITE_TOKEN`。生成器更新实际项目中已明确标记的下载、公告和 RSS 区域。缺少授权或模板契约时保留完整的发布素材，由该站接入后重跑核验。渠道报告记录每个待处理项。固定标签、原发布时刻和已上传附件可安全重试。若需撤回下载或公开通告，另行确认处置方式。
5. 全部公网渠道通过后，在实际开发电脑正常关闭本应用，再执行下列命令。它重新核对公网内容、双架构 SHA、同提交的安装包，经启动验证更新现有程序，将实际安装文件逐一与公有归档比对，最后提交本地状态与真实发布日期。若任一检查失败，保留报告并在同一授权范围内重试。用户打开「关于」时可核验该公开构建。项目当前使用手动更新。

```powershell
./tools/Sync-PublicVersion.ps1 -Version $target -Commit $sha -Authorization "PUBLISH $target@$sha"
```

下一个独立任务的 Prepare 会切回 local。最近公开版继续来自上一次真实发行。单个公开包记录的是打包瞬间的各渠道快照，完整发布后的逐项状态由根台账和公网验证报告保存。

## 恢复、依赖与磁盘

用 `git show RC1.0.0` 查完成记录，用 `git worktree add --detach <新目录> <标签>` 查看历史源码。用对应标签的 global.json、项目和架构锁文件还原依赖再构建。重新编译会有独立的构建 ID 与时间，需逐字节相同的归档时使用保留的 ZIP 和 SHA。标准安装程序只替换有变更的程序文件，启动校验失败自动恢复，旧版能否读取新版用户数据需另做隔离验证。

`tools/WorkspaceStorage.ps1` 的 Measure、Retention、Plan、Clean 用于测量、核验和清理有字节证明的重复文件。长期归档轮换使用 `-Mode RetentionPlan -Online` 预演，再用 `-Mode RetentionClean -Online` 执行。最新有效本地包位于 `artifacts/local-builds/<版本>/<架构>`，公开历史归档位于 `artifacts/published/<tag>`，保留最近三次成功公开版的双架构资产。保护真实保险箱、登录资料、未合并工作树和进行中的任务。

NuGet 的架构锁保存在 build 下，正常还原使用锁定模式。有意升级时分别执行 `dotnet restore -r win-arm64 -p:RestoreLockedMode=false --force-evaluate` 和对应 x64 命令，审阅两份锁后提交。GitHub 匿名接口达到配额时，发布核验可使用仅具读取权限的 `GH_TOKEN` 或待配额恢复后重试。

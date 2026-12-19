# Stealth 账号服务

`worker.js` 同时提供账号、加密同步和现有应用更新路由。RC4.0.0 的桌面端可使用第 5 版 Worker 的账号协议 2。仓库中的文件和本地测试都不会切换线上服务。

## 网页账号中心

RC4.1.0 起，在浏览器访问服务根地址或 `/account` 即可进入账号中心。按网页方式打开 `/health` 会跳转到根地址，使用 `Accept: application/json` 仍会直接返回健康检查结果。服务需通过 HTTPS 提供，回环开发环境除外。

网页和桌面共用已验证的邮箱账号、设备与活动。当前网页登录只查看同步摘要和设备信息，允许给当前浏览器改名、退出本机、指定设备或其他设备。浏览器会话使用有效期为 12 小时的 HttpOnly Cookie，和桌面授权分开。网页无需主密码，不能读取或写入保险箱内容。使用 Resend 测试发件地址时，只能向该服务的注册邮箱投递。

发布时请将 `worker.js` 和它的全部相对导入模块一起打包，保留既有绑定和兼容性标志。RC4.3.1 共十一个模块，包括五个 `account-*.js`、四个 `admin-*.js` 和 `storage-quota.js`。测试文件、模拟邮箱、运维查询和密钥不参与发布。

## 独立的管理后台

[管理后台](https://admin.stealthworkspace.win/) 只接受此 HTTPS 域名。普通 [账号中心](https://id.stealthworkspace.win/) 包括管理员自己的个人账号，继续用邮箱验证码登录。普通站、桌面访问令牌和 Worker 别名均不能授权管理操作。管理域不提供邮箱登录、注册、更新或保险箱同步路由。桌面仅为指定账号显示打开独立网页的链接，地址不含任何凭据。

在管理页依次输入管理密码和 6 位数字密码。每次进入页面都需要重新输入。两道密码均属于知识凭据，应独立于其他服务的密码。它们共同用于一次校验，第一步不发送登录请求。经 Turnstile 验证后，浏览器用随机盐和 PBKDF2-HMAC-SHA256（60 万次）在本机派生 Ed25519 签名密钥。服务器使用已登记的公钥验证绑定管理域的随机挑战。登录要求浏览器支持 Web Crypto 的 Ed25519 和 PKCS #8 导入。登录页的密码不会写入浏览器存储、URL、服务器或审计表。

挑战限时 120 秒，提交后即消耗。浏览器须同时持有后台专用的安全 Cookie 和页面内存中的会话编号。登录 15 分钟后失效，刷新页面重新登录。按滚动 15 分钟统计，同一来源最多 5 次失败，后台共计最多 8 次失败。并发请求在验证前原子占用尝试次数，成功后释放。限制计满后，等旧记录移出时间窗口即可再次尝试。另对同一 IP 每个固定 15 分钟窗口限制 8 次通过人机验证的挑战请求。用边缘限速保护 `/auth/begin`、`/auth/verify`、`/auth/change`。个人账号的发码、登录和同步使用独立接口。

在后台底部点「更改管理密码」，输入当前两道密码，再设置并确认新密码。更改需要重新完成人机验证、当前密钥与新密钥分别对同一变更签名，提交成功后所有管理会话与旧挑战失效。个人账号和保险箱的登录状态不受影响。

### 初始配置与恢复

1. 确认部署账号、D1、R2 和当前 Worker 版本，记录 D1 恢复点，再对原库执行 `schema.sql` 的新增部分。旧版 `service_admins` 必须保持空表，回滚也不要赋予旧角色。
2. 在受信任的本机终端运行 `node cloud-sync-worker/ops/admin-public-key.mjs`，按两次隐藏提示输入密码。不要把密码放进参数、聊天、脚本或日志。输出只有盐值和公钥，仅供配置使用。
3. 根据已核实的唯一账号编号在 `admin_owners` 的唯一槽位 1 绑定已验证账号和对应的 `salt`、`verify_key`。不要按邮箱前缀、注册顺序或客户端输入授权。账号更换或公钥恢复需要经授权的数据库管理操作，同时清除该账号的管理会话和未用挑战。个人账号的邮箱验证码无法重置管理密码。
4. 给 Turnstile 组件保留原有域名并添加管理域。验证 Worker 模块、路由隔离和全局限流后再绑定管理域。回退到不支持独立管理域的版本之前先移除这一域名的绑定，防止其显示普通账号页面。旧版云服务、更新渠道均不在此配置范围内。

## 云空间额度

初始额度为每人 100 MB。重复执行架构脚本会保留默认值、个人额度和所有原有账号。上线前核对 `storage_policy` 只有一行。回退到 RC4.3.0 可保留额度限制，更早的 Worker 不校验额度。

管理后台仅显示打码邮箱、短编号、注册时间、关联状态、有效会话数和用量。按完整邮箱或 12 位编号精确搜索，查询条件通过请求正文提交。后台无法读取保险箱内容、邮箱验证码或个人访问令牌，也不能向其他账号授权。并行编辑按修订号检查，额度修改和审计在同一 D1 事务中完成。

「调整默认额度」影响跟随默认设置的账号和新账号。「调整」为某个账号单独设置额度，「恢复默认」会移除个人设置。以整数 MB 输入，1 MB 为 1,000,000 字节，1 GB 为 1,000 MB。0 MB 阻止增加用量。降低额度不会删除已有资料，仍可下载和恢复。已经获准的在途写入可能在变更后完成。

用量统计所有已索引的加密对象，包括当前和保留版本、旧版对象、已上传的待提交数据。相同密文分片跨版本只计一次。并发上传先按实际增量预留空间，成功后同事务更新索引并释放预留。中断的预留 30 分钟后失效。发生额度不足时会按原有规则尝试回收超过 24 小时、未被任何保留版本或有效上传引用的 V2 数据，再尝试一次。超额返回 `507 quota_exceeded`。网页的「加密数据大小」只统计最近一次成功提交的备份。

用户额度不预分配云服务商的存储，也不能保证整个账号免费。费用另见 [Cloudflare R2 计费说明](https://developers.cloudflare.com/r2/pricing/)。

桌面仍连接旧版官方服务时，使用「账号 → 概览 → 切换到新版」，用原邮箱获取新验证码。切换过程中保留旧登录，验证通过后才保存新的本机登录。旧服务中的资料不会自动迁移。需要旧资料时先在旧服务恢复到本机，再切换到新版并确认同步范围。

## RC4.2.0 连接方式

新登录使用 `https://sync.stealthworkspace.win`，网页账号中心位于 `https://id.stealthworkspace.win/`。两者指向同一套新版服务。桌面端只打开固定网页地址，不传递登录令牌。网页版单独验证邮箱。

旧版服务和新版使用独立数据库。已保存的旧地址和自建地址原样保留，缺少服务器地址的登录记录需要重新验证。旧用户可在登录窗口选择「旧版账号」。下文的就地升级只适用于使用同一个原账号库的服务。

## 桌面更新

RC4.4.2 起，桌面版固定访问 `https://updates.stealthworkspace.win/v1/updates/latest.json`。现有安装用户需手动更新一次。账号迁移与版本发布相互独立，旧服务的账号、令牌和更新清单均保留。

新版服务使用独立的 HTTPS 路由 `https://updates.stealthworkspace.win/v1/updates/*`，指向已绑定 `SYNC_DB` 的生产 Worker。仅在全新且未占用的主机名上添加代理占位记录。保持故障关闭，避免将账号或管理路径挂载到更新域。清单位于 `app_releases` 的 `latest` 行。现有 Worker 负责转发 GitHub 上的指定 ZIP 和安装包。

公布客户端前按 [版本规约](../VERSIONING.md)取得完整版本和提交的批准。确认 GitHub 附件已齐备，在项目目录用 PowerShell 7 生成发布语句。

```powershell
$feed = 'https://updates.stealthworkspace.win/v1/updates/latest.json'
$before = Join-Path $PWD "artifacts/before-$target.json"
Invoke-WebRequest -Uri $feed -MaximumRedirection 0 -OutFile $before
$promotion = ./tools/Publish-Update.ps1 -Version $target -Commit $sha -Authorization "PUBLISH $target@$sha" -UseGitHubCli -D1From $before
$promotion.sql
```

先核对目标数据库、版本、两个架构的 URL、文件大小和 SHA-256，再在已登录的 D1 控制台执行返回的单条语句。第一次初始化须先确认该行不存在，此时把 `-D1From $before` 换成 `-D1From empty`。没有返回行时重新核查最新清单，避免覆盖并行发布。完成后从公网回读版本，逐一核对两种架构的下载和安装包。

如使用 Worker 的 PUT 接口，单独配置新域的发布令牌，客户端和仓库不保存令牌。脚本可读取 `STEALTH_UPDATES_WIN_PUBLISH_TOKEN`，不读取旧域名的凭据。使用 D1 控制台发布无需配置此令牌。

## 现有服务升级

1. 先核对实际运行中的 Worker 主机名、Cloudflare 账户、环境、D1 数据库和已有绑定。记录旧部署版本，保存 D1 可恢复的备份。不要用空数据库覆盖现有服务。
2. 对同一个 D1 先执行完整的 `schema.sql`。新增的是表和索引，重复执行保留现有记录。保留 `users`、`sessions`、`sync_objects`、`sync_chunks` 和 `app_releases`。启用邮件前先用独立的预发布环境演练旧账号升级和恢复。
3. 保留原来的 Worker 密钥和其他绑定。将私有 R2 桶绑定为 `SYNC_R2`。新对象写入 R2，历史 D1 对象仍从 D1 读取。仅开通 R2 服务不会产生绑定。无需公开桶，也不需要向桌面端提供桶令牌。
4. 设置发信服务并核实发件域和收件范围。使用 Resend 时保持 `fetch_redirect_error` 兼容性标志。发布入口是 `worker.js`，仓库中的 `cloudflare.config.ts` 不包含生产绑定。发布前应保留现有环境中的数据库、密钥、路由和更新渠道配置。
5. 读取同一主机的 `GET /health`。期望 `service=stealth-cloud-sync`、`version=5`、`accountProtocol=2`、`partBytes=8388608`。有邮件配置时应为 `emailLogin=true`，绑定 R2 后应为 `storage=r2`。这些值只能证明配置可见。还需在获准的测试环境用受控收件箱验证投递、登录、加密上传、另一设备恢复、字节校验和撤销会话。
6. 保留旧对象直到迁移验证完成。已有账号升级后会撤销其旧会话，V2 新快照不能由 V1 Worker 读取。此时直接回退到 V1 可能重新开放旧登录路径或使旧目录覆盖新资料。应暂停写入并以同一套 D1、R2 和密钥恢复兼容 V2 的服务。

| 配置 | 用途 |
| --- | --- |
| `SYNC_DB` | 原 D1，存放身份、会话、验证码校验记录、快照索引和旧对象 |
| `TOKEN_SECRET` | 原会话签名和验证码校验密钥，保留原值，仅在 Worker 密钥配置中管理 |
| `SYNC_R2` | 可选私有桶。未绑定时桌面端限制新上传文件为 25 MiB。曾使用 R2 的服务必须保持原桶可用 |
| `MAIL_FROM` | 已验证发件人的邮件地址 |
| `EMAIL` 或 `RESEND_API_KEY` | 支持向目标收件人投递的 Cloudflare Email Service 绑定，或 Resend 的发送密钥。两者都有时优先使用绑定 |
| `TURNSTILE_SITE_KEY` | Turnstile 站点公钥，仅验证页使用 |
| `TURNSTILE_SECRET_KEY` | 同一组件的服务端密钥，仅通过 Worker Secret 配置。不能放入客户端、仓库或日志 |
| `AUTH_EMAIL_DAILY_LIMIT` | 全站每天最多尝试发送的验证码数量，按 UTC 日期计数，网页和桌面共用。Resend 默认 90，其他通道默认 1000。有效整数为 1 到 1000000，设为 0 可暂停新发码 |

服务只在验证码验证成功后创建新账号。验证码有效期 5 分钟，重发间隔 60 秒，最多尝试 5 次。每个邮箱每天最多 10 次，每个来源地址每 15 分钟最多 12 次。向邮件服务发出请求前占用额度，发送失败也会占用一次。重发失败时保留之前未过期的验证码及其剩余尝试次数。旧账号需要邮箱验证和原保险箱密钥证明，迁移完成前保留旧版登录。未配置发信服务时，已有旧账号可继续登录，未验证的新注册会被拒绝。

## 从测试发信切换到正式发信

1. 发布前按项目规约核准具体版本和提交，复核新版服务绑定、站点域名及回退版本。保留旧账号库、旧路由和更新渠道。先确保用户可以获取支持验证的桌面版。未支持 Turnstile 的客户端在启用后无法申请新验证码。
2. 在 Turnstile 的托管组件中仅允许实际使用的主机名，包括仍提供服务的 Workers 开发域名。两个密钥必须配套。网页和桌面分别用 `stealth_web` 和 `stealth_desktop`，服务端在发信前核对一次性令牌、请求主机和用途。桌面在独立临时 WebView 中完成验证。通过边缘限流的请求也需要服务端验证。
3. 如果密钥曾暴露，恢复账号访问后先[撤销旧密钥并检查使用记录](https://resend.com/docs/knowledge-base/how-to-handle-a-leaked-api-key)。新密钥通过 Worker Secret 保存，勿放入聊天、命令行参数、源代码或日志。保持测试发件人，启用两项 Turnstile 配置和发信额度。执行 `./tools/Test-AccountService.ps1 -Expect ProtectedTest`，用获准的测试邮箱验证网页和桌面端实际登录。
4. 在 Resend 验证独立发件子域 `auth.stealthworkspace.win`。按该账号实际提供的记录设置 DNS。使用权限仅限该域发信的密钥，将 `MAIL_FROM` 切换为已通过验证的发件地址，例如 `Stealth <noreply@auth.stealthworkspace.win>`。只有 Resend 自带的受限测试发件人允许两项人机验证配置均为空。自定义发件人和 Cloudflare 邮件绑定都要求配置完整，同时存在两种通道时也适用。
5. 执行 `./tools/Test-AccountService.ps1 -Expect ProtectedPublic`。默认的 `Inspect` 只查看当前状态。脚本仅发送匿名 GET 请求，不会触发验证码。检查配置后，还要用经同意的非管理员测试邮箱验证真实投递、登录和退出。异常时可将发信上限设为 0，保留已登录会话、原数据库和加密对象。不要切回不校验令牌的公开发信版本。

## 站长查看运行情况

使用具备对应数据库访问权的 Cloudflare 账号，在新版 Worker 的 `SYNC_DB` 所指向的 D1 控制台手动运行 [只读统计](ops/account-status.sql)。查询只返回汇总值，独立后台之外不提供用户管理接口。可查看注册和已验证账号数、已绑定保险箱数、未过期会话数、暂时锁定的保险箱验证数、可用验证码数和当日发信尝试数。会话数包含网页和桌面，同一用户可能有多个会话。发信次数为 `NULL` 表示尚无全站计数，实际投递结果以邮件服务记录为准。

同步在客户端加密。媒体按 8 MiB 的密文分段，以摘要去重并支持重试。服务先暂存目录、清单和密文分段引用，在 D1 事务里检查会话、分段索引和预期版本，再切换当前快照。服务保留当前和上一份快照的引用。后续提交可分批清理超过一天的无引用 V2 对象。旧版 D1 数据不在此清理范围。修改主密码时，凭据和新快照在同一次事务中提交。

## 本地验证

在仓库根目录使用支持 `node:sqlite` 的 Node.js 24 和 PowerShell 7。所有客户端测试都需要新的输出目录。

```powershell
node --test cloud-sync-worker/*.test.mjs
dotnet build
$app = "bin/Debug/net10.0-windows10.0.26100.0/win-$([Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant())"
$out = "artifacts/accounts-$([Guid]::NewGuid().ToString('N'))"
./tools/Test-Account.ps1 -AppDirectory $app -OutputDirectory $out
./tools/Test-Account.ps1 -AppDirectory $app -OutputDirectory "$out-check" -VerifyHuman
```

`fixture.mjs` 和 `loopback.mjs` 是本机测试用的内存数据库、模拟 R2 和模拟邮箱，只在回环地址处理合成账号。不要作为 Worker 部署。运行集成回归时，将 `STEALTH_TEST_MAILBOX` 指向 `node cloud-sync-worker/loopback.mjs <全新目录>` 创建的目录，再运行 `tools/Test-Core.ps1`。加 `--d1` 可单独验证无 R2 的路径。完成后在该目录写入名为 `stop` 的文件以结束本地服务，并清除测试进程的环境变量。正式桌面包不开放自测入口。

`-VerifyHuman` 使用模拟验证服务，先让一次验证过期，确认没有发信，再完成两台模拟电脑的登录和恢复。测试网页版可手动给回环服务传入 `--web --verification`，仅使用 `@example.invalid` 测试地址。两种测试都不调用真实邮件或人机验证服务。

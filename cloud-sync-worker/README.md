# Stealth 账号服务

`worker.js` 同时提供账号、加密同步和现有应用更新路由。RC4.0.0 的桌面端可使用第 5 版 Worker 的账号协议 2。仓库中的文件和本地测试都不会切换线上服务。

## 网页账号中心

RC4.1.0 起，在浏览器访问服务根地址或 `/account` 即可进入账号中心。按网页方式打开 `/health` 会跳转到根地址，使用 `Accept: application/json` 仍会直接返回健康检查结果。服务需通过 HTTPS 提供，回环开发环境除外。

网页和桌面共用已验证的邮箱账号、设备与活动。当前网页登录只查看同步摘要和设备信息，允许给当前浏览器改名、退出本机、指定设备或其他设备。浏览器会话使用有效期为 12 小时的 HttpOnly Cookie，和桌面授权分开。网页无需主密码，不能读取或写入保险箱内容。使用 Resend 测试发件地址时，只能向该服务的注册邮箱投递。

发布时请将 `worker.js` 及其四个相对导入模块 `account-web.js`、`account-layout.js`、`account-styles.js`、`account-client.js` 一起打包，保留既有绑定和兼容性标志。新页面复用账号协议 2 的表，不需要额外迁移。测试文件与模拟邮箱不参与发布。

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

服务只在验证码验证成功后创建新账号。验证码有效期 5 分钟，重发间隔 60 秒，最多尝试 5 次。邮箱和来源地址会分别限流。旧账号需要邮箱验证和原保险箱密钥证明，迁移完成前保留旧版登录。未配置发信服务时，已有旧账号可继续登录，未验证的新注册会被拒绝。

同步在客户端加密。媒体按 8 MiB 的密文分段，以摘要去重并支持重试。服务先暂存目录、清单和密文分段引用，在 D1 事务里检查会话、分段索引和预期版本，再切换当前快照。服务保留当前和上一份快照的引用。后续提交可分批清理超过一天的无引用 V2 对象。旧版 D1 数据不在此清理范围。修改主密码时，凭据和新快照在同一次事务中提交。

## 本地验证

在仓库根目录使用支持 `node:sqlite` 的 Node.js 24 和 PowerShell 7。所有客户端测试都需要新的输出目录。

```powershell
node --test cloud-sync-worker/*.test.mjs
dotnet build
$app = "bin/Debug/net10.0-windows10.0.26100.0/win-$([Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant())"
$out = "artifacts/accounts-$([Guid]::NewGuid().ToString('N'))"
./tools/Test-Account.ps1 -AppDirectory $app -OutputDirectory $out
```

`fixture.mjs` 和 `loopback.mjs` 是本机测试用的内存数据库、模拟 R2 和模拟邮箱，只在回环地址处理合成账号。不要作为 Worker 部署。运行集成回归时，将 `STEALTH_TEST_MAILBOX` 指向 `node cloud-sync-worker/loopback.mjs <全新目录>` 创建的目录，再运行 `tools/Test-Core.ps1`。加 `--d1` 可单独验证无 R2 的路径。完成后在该目录写入名为 `stop` 的文件以结束本地服务，并清除测试进程的环境变量。正式桌面包不开放自测入口。

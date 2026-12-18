# 参与开发

先阅读 [协作规则](AGENTS.md)、[版本规约](VERSIONING.md)、[开发说明](docs/DEVELOPMENT.md) 和 [隐私边界](docs/PRIVACY.md)。

[新建 Issue](https://github.com/canonliuliang/StealthWorkspace/issues/new/choose) 时，选择「Bug 报告」并提供非私密的最小复现案例，或选择「功能建议」说明使用场景和期望结果。涉及漏洞时，请阅读[安全报告指南](SECURITY.md)，通过[私密报告入口](https://github.com/canonliuliang/StealthWorkspace/security/advisories/new)提交。

改动应聚焦一个可验证的问题，说明触发条件、修改后的行为与验证结果。涉及加密、数据迁移、删除、媒体流或浏览器生命周期时补充有意义的回归检查。不要在公开 PR 中附带真实保险箱、网络抓包或个人路径。

浏览器改动可在回环测试页面覆盖来源切换、弹窗、暂停下载和离线存储。性能报告请写明对比标签、实际集合规模、运行时、样本次数及退化场景。

新增收藏导入、设置读取或归档恢复功能时，请验证目标文件已存在、任务取消、两个空间切换和保存中断的路径。

修改登录、站点数据或退出清理时，可用两个本地测试站点和全新测试库运行 `node tools/Test-LoginRetention.mjs <程序目录> <新的测试目录> --exercise-crash --exercise-clear-all --exercise-last-tab`，同时核对服务端登录状态与浏览器历史数据库。[场景和判定方法](docs/R161-DAILY-BROWSING.md)

提交原创贡献时，请确认你有权按本项目的 GPL-3.0-only 和 Windows 组件链接许可提供这些改动。引入第三方代码或素材时一并提供来源、适用许可和版权声明。[项目许可](LICENSE) · [链接许可](WINDOWS-LINKING-EXCEPTION.txt)

维护者准备对外发行时，请按[发布与推广检查清单](docs/RELEASE-PROMOTION-CHECKLIST.md)核对源码、附件和各渠道。

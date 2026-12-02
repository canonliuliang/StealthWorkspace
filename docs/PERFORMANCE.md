# 本机性能验收

用同一台电脑、同一架构、相同电源模式比较基线和候选。启动计时使用实际 Release 安装包。网页、文件和保险箱的专项测试只用本地合成样本。先验证结果正确，再比较耗时和内存。修改加密、去重、取消和锁定路径时，必须同时通过相应的数据完整性回归。

## 启动与内存

RC3.0.0 的 Windows SDK 投影按微软分发清单保留原始 DLL。为分辨启动差异，曾在本机仅替换这两份投影进行 5 对交替诊断，其余文件取自同一候选版本。原厂 IL 与旧 ReadyToRun 投影相比，锁页加载中位数从 303.3 毫秒变为 322.9 毫秒，峰值工作集中位数从 177.86 MiB 变为 184.44 MiB。该实验衡量特定组件的成本。正式版本之间的结果使用下述 20 对完整包测量。[Windows 组件分发与原件校验](LICENSING.md)

```powershell
./tools/Test-ReleasePerformance.ps1 -BaselineDirectory $baselineApp -CandidateDirectory $candidateApp -OutputDirectory $newReport -Pairs 20
```

两个目录都是已提交源码生成的同架构 Release 程序目录。关闭正在运行的编译、录屏和其他压测，保持同一电源设置。脚本先为每版预热一次，随后以交替顺序运行 20 对。每次用全新的隔离数据启动独立进程，结束时检查锁页可见、保险箱锁定、浏览器清理和临时目录回收。这里的“启动”指新进程启动，操作系统文件缓存已预热。重启电脑后的首次启动需另行测量。

- **首次可见窗口**从发起进程启动计至检测到主窗口，观察间隔约 15 ms。报告给出中位数和 P95，P95 采用线性插值。
- **锁页加载**记录操作系统创建进程至锁页触发 Loaded 并完成状态检查的时间。RC1.1.0 开始输出此项。两个包均有数据时，脚本才作版本间比较。
- **进程峰值工作集**使用启动至退出期间 Windows 记录的进程峰值。此指标适用于锁页阶段，网页渲染子进程应由浏览器专项另行统计。

项目默认回归预算为窗口出现时间的中位数最多增加 5%、P95 最多增加 10%、峰值工作集的中位数最多增加 5%。若两版均支持锁页计时，其预算与窗口出现时间相同。预算可通过参数调整，竞赛提供的绝对时限应单独核对。超出默认预算时脚本以失败退出并保留报告。

`samples.csv` 包含预热与所有正式样本，`results.json` 包含编译身份、程序哈希、机器信息、预算及结果。每个进程的启动核验另存为文本。用新目录保存复测，保留波动、失败及复测原因。

## 专项性能复现

```powershell
./tools/Test-UI.ps1 -Mode TabGroupsBaseline -AppDirectory $debugApp -KeepFixtureData
./tools/Test-UI.ps1 -Mode TabGroups -AppDirectory $debugApp -KeepFixtureData
./tools/Test-UI.ps1 -Mode VideoPerformance -AppDirectory $debugApp -ReducedMotion -KeepFixtureData
./tools/Measure-VaultExport.ps1 -BaselineAssembly $baselineDll -CandidateAssembly $candidateDll -OutputDirectory $newProbeDirectory -Pairs 20
```

标签组专项用同一套 18 页本地网页对照一次性加载和按需加载，记录创建控件数、实际 WebView 数和文档请求数。切换、关闭和锁定后的请求数也需符合预期。视频专项通过浏览器读取合成 WebM，分别记录加密入库耗时、托管分配及工作集。对照两份包含相同测试入口的 Debug 构建，每次解密核对 SHA-256。两项界面测试都需要支持诊断入口的 Debug 版本。

小文件专项交替调用两个构建的实际解密路径，计入文件写入与刷新。使用新的工作目录，比较空文件、16 KiB、512 KiB 和跨分块文件，逐次验证字节。托管分配是该操作的分配量，不代表进程常驻内存。生成代码的探针目录请放在 `artifacts` 或仓库以外。

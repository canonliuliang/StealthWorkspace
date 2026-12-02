# 源码授权与二进制分发

RC3.0.0 开始，项目权利人将原创程序、构建脚本和原创文档按 **GPL-3.0-only** 提供。附加许可允许通过公开接口与指定的 Windows 平台组件链接和分发。收到程序的人可按 GPL 使用、研究、修改和再分发其覆盖的代码。授权文件保留在仓库和每份便携包中。[GPL 原文](../LICENSE) · [第 7 节附加许可](../WINDOWS-LINKING-EXCEPTION.txt) · [GNU 链接例外说明](https://www.gnu.org/licenses/gpl-faq.html#GPLIncompatibleLibs)

## 本版核对范围

检查了当前提交祖先的作者记录、品牌来源、源码中的外来版权标识、两个架构的 NuGet 锁、已还原包的 nuspec、供应商许可及便携 ZIP 的实际文件。历史提交来自项目维护者及更新发布记录的自动化账户。项目自绘图标有可复现源文件。网站的第三方标志及第三方作品的权利仍属各自权利人。旧版的历史记录保留原状。[品牌来源](../Assets/AppIcon.README.md) · [网站素材记录](../website/BRAND-ASSETS.md)

| 依赖 | 锁定版本与处理 |
| --- | --- |
| AngleSharp | 1.10.5，MIT。保留作者声明及全文。[对应源码](https://github.com/AngleSharp/AngleSharp/tree/ce77086cb6637b466268ed8003f079039a85d602) |
| .NET 及 ProtectedData | 10.0.15。运行时保留 MIT 及第三方声明。随包的 Windows `coreclr.dll` 和对应架构的 `Microsoft.DiaSymReader.Native` DLL 适用微软 .NET Library License，包内保留原始 HTML。[微软逐文件说明](https://github.com/dotnet/core/blob/main/license-information-windows.md) · [官方条款](https://dotnet.microsoft.com/en-us/dotnet_library_license.htm) · [源码](https://github.com/dotnet/dotnet/tree/8e0f8ed2312954727f8919d7d1c2f78b483b4ee7) |
| Windows SDK .NET 投影 | Microsoft.Windows.SDK.NET.Ref 10.0.26100.57 的 `Microsoft.Windows.SDK.NET.dll` 和 `WinRT.Runtime.dll` 用于调用 WinRT。微软分发清单允许随程序原样分发这两份文件。打包时逐个比对微软 NuGet 包内的 SHA-256，并附其 licenseUrl 指向的原始 RTF。[官方分发清单](https://learn.microsoft.com/legal/windows-sdk/redist#microsoftwindowssdknetref) · [官方条款](https://aka.ms/WinSDKLicenseURL) |
| System.Numerics.Tensors | 9.0.0，MIT，按包清单保留声明。[对应源码](https://github.com/dotnet/runtime/tree/9d5a6a9aa463d6d10b0b0ba6d5982cc82f363dc3) |
| Windows App SDK、WinUI、Windows ML | 已还原的 2.6.5 系列与 ML 2.4.89 的二进制附带微软条款。SDK §3 列出可分发文件和接受条款的要求。保留专用链接许可及供应商通知。上游某些源码采用 MIT，各二进制包仍适用其实际文件所载条款。[微软发行说明](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads) |
| WebView2 | SDK 1.0.3719.77 的 LICENSE 为三条款 BSD，另有 NOTICE。系统中的 Evergreen 引擎独立安装和更新。随包分发的客户端组件遵循 SDK 声明。[微软分发文档](https://learn.microsoft.com/microsoft-edge/webview2/concepts/distribution) |
| Windows SDK 和 MSIX 构建工具 | 锁文件记录 Windows SDK BuildTools 10.0.28000.2957 及 MSIX 1.7.261102100，依各自 SDK 条款用于构建。SDK 工具不作为 Stealth 原创代码分发。 |

## 提供对应源码

包内 SOURCE.txt 标识精确提交、源码归档 URL 和构建入口。公开构建附带当时使用的版本快照。发行方应在两个架构的下载位置同时提供对应提交的免费源码下载，保留构建脚本、锁文件和通知。重发修改版时需提供自己实际构建的对应源码。向外部分销商和终端用户提供微软二进制组件前，须按 Windows App SDK、Windows ML、Windows SDK 和 .NET Library 的各自分发条款落实接收方同意流程。该义务仅针对相应微软组件，Stealth 原创代码的 GPL 权利独立于微软组件条款。[GNU GPLv3 第 6、7 节](https://www.gnu.org/licenses/gpl-3.0.html) · [第三方声明](../THIRD-PARTY-NOTICES.md)

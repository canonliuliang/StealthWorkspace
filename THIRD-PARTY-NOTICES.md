# Third-party components

Stealth uses third-party components under their respective licenses and notices. This file does not replace those license terms. Stealth is an independent project, not a Microsoft product.

| Component | Project / license information |
| --- | --- |
| .NET runtime | [MIT license and third-party notices](https://github.com/dotnet/runtime). Windows coreclr.dll and Microsoft.DiaSymReader.Native for the target architecture use the [Microsoft .NET Library License](licenses/Microsoft-DotNet-Library-License.htm). [Microsoft's per-file inventory](https://github.com/dotnet/core/blob/main/license-information-windows.md) |
| Microsoft.Windows.SDK.NET.Ref 10.0.26100.57 | Microsoft.Windows.SDK.NET.dll and WinRT.Runtime.dll are Windows SDK redistributables. [Vendor license](licenses/Microsoft-Windows-SDK-License.rtf) · [Microsoft redistribution list](https://learn.microsoft.com/legal/windows-sdk/redist#microsoftwindowssdknetref) |
| Windows App SDK / WinUI | https://github.com/microsoft/WindowsAppSDK and https://github.com/microsoft/microsoft-ui-xaml |
| Windows SDK and build tools | Microsoft license terms supplied with the NuGet packages |
| Microsoft Edge WebView2 | https://developer.microsoft.com/microsoft-edge/webview2/ |
| AngleSharp, used to read bookmark HTML locally | https://github.com/AngleSharp/AngleSharp/blob/ce77086cb6637b466268ed8003f079039a85d602/LICENSE |
| SkiaSharp, used as a built-in WebP and fallback image decoder | https://github.com/mono/SkiaSharp/blob/main/LICENSE.md |
| System.Security.Cryptography.ProtectedData | https://github.com/dotnet/runtime |

WebView2 Evergreen Runtime is installed and serviced separately by Microsoft; it is not embedded in the portable ZIP. System codecs remain Windows components. The original Stealth icon's provenance is recorded in `Assets/AppIcon.README.md` in the source repository.

## Distribution with Stealth

Original Stealth code is GPL-3.0-only with the additional Windows linking
permission in WINDOWS-LINKING-EXCEPTION.txt. The Windows App SDK NuGet
redistributables and Windows ML binaries remain under Microsoft terms. The
WebView2 SDK package at 1.0.3719.77 includes a three-clause BSD notice.
Evergreen is a separate Microsoft product. AngleSharp and the MIT-licensed .NET
components retain their MIT notices. The package's licenses directory includes
the corresponding vendor notices. GitHub and Windows marks on the project
website retain their owners' rights; see website/BRAND-ASSETS.md.

## AngleSharp license

The MIT License (MIT)

Copyright (c) 2013 - 2026 AngleSharp

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

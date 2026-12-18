# CatRTC Windows SDK

**1.0.0-alpha.1 · Windows x64 · .NET 8**。本预览版提供音频设备、混音、PCM 缓冲和会话接口。原生层尚未实现远端音轨传输，进房返回值只能用于本地流程联调。请勿用于生产通话。

## 安装

项目使用目标框架 net8.0-windows10.0.20348.0，运行平台为 x64。可通过 [GitHub Packages](https://github.com/qssisok/catrtc-windows-sdk/packages) 安装，也可在 Windows 的 PowerShell 中从 [Release](https://github.com/qssisok/catrtc-windows-sdk/releases/tag/v1.0.0-alpha.1) 下载到本地 NuGet 源。

~~~powershell
$feed = New-Item -Type Directory -Force .\catrtc-feed
$base = "https://github.com/qssisok/catrtc-windows-sdk/releases/download/v1.0.0-alpha.1"
$file = "Keke.CatRTC.Net.1.0.0-alpha.1.nupkg"
Invoke-WebRequest "$base/$file" -OutFile "$feed\$file"
$hash = ((Invoke-RestMethod "$base/SHA256SUMS") -split '\s+')[0]
if ((Get-FileHash "$feed\$file").Hash -ne $hash) { throw "校验失败" }
dotnet nuget add source $feed.FullName --name CatRTC-local --configfile .\NuGet.Config
dotnet add package Keke.CatRTC.Net --version 1.0.0-alpha.1
~~~

首次使用本地源时先在项目目录执行 dotnet new nugetconfig。已有 NuGet.Config 时保留原文件，确保保留 nuget.org 以还原 NAudio。重复安装可跳过已配置的源。

## 验证安装

~~~csharp
using Keke.CatRTC.Net;

await using var rtc = new CatRtcEngine();
foreach (var input in rtc.EnumerateInputDevices())
    Console.WriteLine(input.FriendlyName);
~~~

设备为空时检查 Windows 麦克风权限和输入设备。输出目录须包含 win-x64 原生库。请勿将会话 Token、密钥或真实设备信息写入公开日志。

[三端接入与版本说明](https://github.com/qssisok/CatRTCKit#readme) · [提交问题](https://github.com/qssisok/catrtc-windows-sdk/issues)

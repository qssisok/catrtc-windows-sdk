# CatRTC Windows SDK

**1.0.0-alpha.1 · Windows x64 · .NET 8**。本预览版提供音频设备、混音、PCM 缓冲和会话接口。原生层尚未实现远端音轨传输，进房返回值只能用于本地流程联调。请勿用于生产通话。

## 安装

项目使用目标框架 net8.0-windows10.0.20348.0，运行平台为 x64。在项目目录的 PowerShell 中执行。使用项目级 NuGet 配置，保留 nuget.org 以还原 NAudio。已配置 CatRTC 源时只需执行最后一行。

~~~powershell
if (!(Test-Path .\nuget.config)) { dotnet new nugetconfig }
dotnet nuget add source https://qssisok.github.io/CatRTCKit/nuget/index.json --name CatRTC --configfile .\nuget.config
dotnet add package Keke.CatRTC.Net --version 1.0.0-alpha.1
~~~

### 从发行包安装

如需使用本地源，可改用 [Windows 发行包](https://github.com/qssisok/catrtc-windows-sdk/releases/tag/v1.0.0-alpha.1)。以下命令包括下载和校验。

~~~powershell
if (!(Test-Path .\nuget.config)) { dotnet new nugetconfig }
$feed = New-Item -Type Directory -Force .\catrtc-feed
$base = "https://github.com/qssisok/catrtc-windows-sdk/releases/download/v1.0.0-alpha.1"
$file = "Keke.CatRTC.Net.1.0.0-alpha.1.nupkg"
Invoke-WebRequest "$base/$file" -OutFile "$feed\$file"
$hash = ((Invoke-RestMethod "$base/SHA256SUMS") -split '\s+')[0]
if ((Get-FileHash "$feed\$file").Hash -ne $hash) { throw "校验失败" }
dotnet nuget add source $feed.FullName --name CatRTC-local --configfile .\nuget.config
dotnet add package Keke.CatRTC.Net --version 1.0.0-alpha.1
~~~

已配置本地源时可跳过重复添加源的命令。

## 验证安装

~~~csharp
using Keke.CatRTC.Net;

await using var rtc = new CatRtcEngine();
foreach (var input in rtc.EnumerateInputDevices())
    Console.WriteLine(input.FriendlyName);
~~~

设备为空时检查 Windows 麦克风权限和输入设备。输出目录须包含 win-x64 原生库。请勿将会话 Token、密钥或真实设备信息写入公开日志。

[三端接入与版本说明](https://qssisok.github.io/CatRTCKit/) · [提交问题](https://github.com/qssisok/catrtc-windows-sdk/issues)

# CatRTC Windows SDK

**Keke.CatRTC.Net 1.0.1 · .NET 8 · Windows x64**

在 Windows 桌面应用中加入 CatRTC 语聊房，收听远端音轨，获得麦位授权后发布麦克风音频。与 Android、iOS 同房时，各端使用同一房间 ID、同一服务商和一致的房间加密配置，每个终端使用独立的 UID 和短期 Token。

## 安装

将应用项目设为 `net8.0-windows10.0.20348.0`，以 `win-x64` 运行和发布。在项目目录打开 PowerShell，添加免登录的 CatRTC NuGet 源，并保留 nuget.org 以还原依赖。已配置此源时只需执行最后一行。

~~~powershell
if (!(Test-Path .\nuget.config)) { dotnet new nugetconfig }
dotnet nuget add source https://qssisok.github.io/catrtc-ios-sdk/nuget/index.json --name CatRTC --configfile .\nuget.config
dotnet add package Keke.CatRTC.Net --version 1.0.1
~~~

NuGet 会还原 Livekit.Rtc.Dotnet 0.1.8 和 NAudio、NAudio.Wasapi、NAudio.Asio 2.2.1。部署时保留 `dotnet publish -c Release -r win-x64` 的完整输出，包括 `livekit_ffi.dll`。也可从 [GitHub Releases](https://github.com/qssisok/catrtc-windows-sdk/releases) 下载对应版本的 nupkg，按 SHA256SUMS 校验后加入本地 NuGet 源。

## 进房与麦位操作

示例用于 .NET 控制台项目。将参数依次设为业务网关 HTTPS 根地址、当前用户 UID 和房间 ID。网关需支持 CatRTC 的取票和遥测接口。需要登录态时，给 `CatGatewayClient` 传入由宿主管理、已配置业务鉴权的 `HttpClient`。生产环境由服务端核验身份和麦位，客户端不保存签名密钥。

~~~csharp
using System;
using Keke.CatRTC.Net;
using Keke.CatRTC.Net.Protocol;

if (args.Length != 3) throw new ArgumentException("需要网关地址、UID 和房间 ID");
using var gateway = new CatGatewayClient(new Uri(args[0]));
await using var rtc = new CatRtcEngine(gateway);

rtc.OnConnectionFatalError += (code, reason) =>
    Console.Error.WriteLine($"RTC {code} {reason}");
rtc.OnTelemetryError += kind => Console.Error.WriteLine($"遥测异常 {kind}");
rtc.OnMediaSample += s => Console.WriteLine(
    $"{s.Role} muted={s.Muted} mode={s.AudioMode} tx={s.TxKbps:F1} rx={s.RxKbps:F1} kbps");

var config = await gateway.FetchJoinConfigAsync(args[1], args[2]);
if (config.Provider != "catrtc")
    throw new InvalidOperationException("请按业务返回的服务商路由");
int result = await rtc.JoinRoomAudioAsync(config);
if (result != CatErrorCode.Ok)
    throw new InvalidOperationException($"进房失败 {result}");

try
{
    Console.WriteLine("业务授权后输入 seat 上麦，open 开麦，mute 闭麦，down 下麦，quit 退房");
    while (Console.ReadLine() is string command && command != "quit")
    {
        bool ok = command switch
        {
            "seat" => await rtc.SetRoleTypeAsync(CatRole.Broadcaster),
            "open" => await rtc.SetMicrophoneMutedAsync(false),
            "mute" => await rtc.SetMicrophoneMutedAsync(true),
            "down" => await rtc.SetRoleTypeAsync(CatRole.Audience),
            _ => false
        };
        Console.WriteLine(ok ? "操作完成" : "操作失败，请检查麦位授权和设备");
    }
}
finally
{
    await rtc.LeaveChannelAsync();
}
~~~

- **进房**默认是听众，自动订阅、播放远端音频，不打开麦克风。已有业务服务端下发的 `CatRtcConfig` 时可直接传给 `JoinRoomAudioAsync`。启用房间加密时须同时传入密钥与盐。请勿记录完整配置或 Token。
- **上麦和开麦**分两步。先由业务服务授予麦位及麦克风发布权限，再调用 `seat` 对应的方法切换本地角色。仅当 `open` 返回 `true` 时才将界面更新为开麦。未获发布权限可能收到 `-5`。
- **闭麦和下麦**都停止采集并保持收听。闭麦保留麦位，可再次开麦。下麦取消发布并切回听众，宿主还需调用自己的业务接口释放麦位。服务端撤销发布权限后，需要重新获权、上麦、开麦。
- **仅关闭远端播放**可调用 `SetMuteAllRemoteAudioStreams(true)`，恢复时传 `false`。远端仍可被订阅和解码。
- **长会话**在进房前订阅 `OnTokenPrivilegeWillExpire`。收到提醒后向业务服务获取同房、同 UID 的新凭证并调用 `rtc.RefreshAuthInfo(newToken)`。这会更新网关请求凭证和到期提醒，媒体重连凭证由 LiveKit 管理。房间或密钥变化时应退房后重新进房。
- 事件可能在工作线程触发。更新界面时切回 UI 线程，避免阻塞回调。切房前等待 `LeaveChannelAsync()` 完成，最终释放引擎后再释放网关。

## 媒体音与设备

房间使用 **WASAPI 共享模式**，默认输入和输出均按 Windows 的 `Role.Multimedia` 选择。入房前可通过 `EnumerateInputDevices()`、`EnumerateOutputDevices()` 获取活动设备，选择共享模式输入并调用 `SetInputDevice(id, WindowsAudioDriverType.WasapiShared)` 和 `SetOutputDevice(id)`。切换设备需先退房。

- 在 Windows 隐私设置中允许桌面应用使用麦克风。进房需要有效输出设备，开麦还需要可用输入设备。遇到 `1001` 检查权限，遇到 `1002` 检查设备状态、占用和音频格式。
- 当前在线麦克风和播放混音使用 48 kHz 单声道 PCM。音质档位影响编码策略，选择 `MusicStereo` 也不会将麦克风变成立体声。**1.0.1 在共享外放路径启用 WebRTC 回声消除（AEC）。** 采用实际送往输出端的混音作为参考，处理麦克风时不额外开启自动增益、降噪和高通。耳机、听筒及显式 StudioDirect 直通时旁路。手工创建配置且未指定档位时默认使用 MusicStereo。 蓝牙设备的实际模式和音质取决于系统、驱动和设备。

## 水晶球与本地诊断

传入 `CatGatewayClient` 后，引擎使用当前房间 Token 以 Bearer 方式向 `v2/rtc/telemetry` 依次发送 `join`、周期性 `stats` 和 `leave`。无网关的 `new CatRtcEngine()` 仍可用业务下发的配置进房并接收本地快照，不会自动上传。采样目标间隔约一秒，网络或状态切换可能导致间隔变长。

| 核对项 | 读数含义 |
| --- | --- |
| 角色、静音与电平 | 按房间、UID、时间段对照 `OnMediaSample`。上麦后可以保持闭麦。开麦说话时查看 `AudioLevel`（0–100）和上行码率。 |
| 设备与路由 | `AudioMode` 为 `WASAPI_SHARED_MULTIMEDIA` 时表示共享媒体路径。`Input` 和 `Route` 反映可识别的端点类别。`SampleRateHz` 为系统共享混音格式的采样率，采集期间取输入，否则取输出。 |
| 回声消除 | 开麦时查看 `AecEnabled`。仅当回声处理器工作且收到新鲜播放参考时为 true。旁路或参考中断时为 false，未发布时为空。`AudioLevel` 取自发送前的处理结果。 |
| 网络 | 收发码率按 RTP 字节增量计算。上行丢包取远端反馈，下行丢包按接收与丢失包增量计算。RTT 优先取选中候选对，抖动优先取接收端。首次采样、静音、换轨或统计不可用时，部分字段可能为空，不应补零。 |
| 本地播放 | `OnRemoteAudioSample` 提供逐轨解码计量。`DecodedFrames` 汇总各轨解码样本帧，`RenderedFrames` 统计播放回调读出的混音样本帧，二者及对应电平仅用于本地诊断，不上传水晶球。输出设备是否实际发声仍需听测。 |

联调时让各端轮流说话，核对发送端采集、上行以及接收端下行、解码、播放和实际听感。逐端执行闭麦、重开、下麦和重新上麦，观察对应方向变化及反向收听是否持续。多人的下行码率是汇总值，应结合逐轨回调排查。收到 `OnTelemetryError` 时检查统计可用性、网关响应和凭证。

### 回声与音质验收

Windows x64 自动测试用延迟和反射路径模拟外放回声，分别测量回声衰减、近端独讲和双讲的人声变化。实际设备上建议用两台分隔的终端轮流说话、再同时说话。检查远端回传声、近端吞字和音乐动态。请在目标声卡、扬声器和驱动组合上另做听测，避免叠加宿主的第二套回声消除。

## 从 1.0.0-alpha.1 迁移

1. 更新包版本，清理旧发布目录，重新还原并发布。移除手动复制的旧 `catrtc_ffi.dll`，使用 NuGet 提供的 LiveKit 原生运行库。
2. 改用有效的在线会话配置。需要确认开闭麦结果时，使用具体类型 `CatRtcEngine` 的 `SetMicrophoneMutedAsync`。兼容接口 `SetMuteLocalAudioStream` 不返回异步结果。注入网关后无需重复手工上报。
3. ASIO、WASAPI 独占、进程内录、伴奏及音效混音仅限独立组件的本地离线处理，未接入在线房间。房间引擎的相关兼容接口可能返回 `CatErrorCode.Unsupported`、`false` 或不执行操作。

[三端接入与版本说明](https://qssisok.github.io/catrtc-ios-sdk/) · [提交问题](https://github.com/qssisok/catrtc-windows-sdk/issues)

# CatRTC Windows SDK

**Keke.CatRTC.Net 1.9.8 · .NET 8 · Windows x64**

在 Windows 桌面应用中加入 CatRTC 语聊房，收听远端音轨，获得麦位授权后发布麦克风音频。与 Android、iOS 同房时，各端使用同一 AppID、同一业务房间 ID、同一服务商和一致的房间加密配置，每个终端使用独立的 UID 和短期 Token。

[版本记录](https://github.com/qssisok/catrtc-windows-sdk/blob/main/CHANGELOG.md)

从 1.9.5 至 1.9.7 的任一版本升级到 1.9.8，只需更新 NuGet 包并重新构建。继续使用现有网关根地址、AppID 和业务 Token。重新进房后，在水晶球核对 Windows 端上报的 SDK 版本为 1.9.8。

非 AppID 房间如需整房切换声网与 CatRTC，请先升级到 1.9.3 网关。宿主需另行集成声网、分别取票、按最新路由切换引擎并上报回执。安装此包不会自动切换引擎，AppID 房间继续使用 CatRTC。

## 安装

将应用项目设为 `net8.0-windows10.0.20348.0`，以 `win-x64` 运行和发布。在项目目录打开 PowerShell，添加免登录的 CatRTC NuGet 源，并保留 nuget.org 以还原依赖。已配置新源时只需执行最后一行。旧版使用同名源时，将第一条源管理命令换为 `dotnet nuget update source CatRTC --source https://qssisok.github.io/catrtc-ios-sdk/nuget/index.json --configfile .\nuget.config`。

~~~powershell
if (!(Test-Path .\nuget.config)) { dotnet new nugetconfig }
dotnet nuget add source https://qssisok.github.io/catrtc-ios-sdk/nuget/index.json --name CatRTC --configfile .\nuget.config
dotnet add package Keke.CatRTC.Net --version 1.9.8
~~~

NuGet 会还原 Livekit.Rtc.Dotnet 0.1.8 和 NAudio、NAudio.Wasapi、NAudio.Asio 2.2.1。部署时保留 `dotnet publish -c Release -r win-x64` 的完整输出，包括 `livekit_ffi.dll`、`catrtc_livekit_ffi.dll` 和 `catrtc_rnnoise.dll`。也可从 [GitHub Releases](https://github.com/qssisok/catrtc-windows-sdk/releases) 下载对应版本的 nupkg，按 SHA256SUMS 校验后加入本地 NuGet 源。

## 进房与麦位操作

在开发者平台创建应用。AppID 为 8 至 32 位 ASCII 字母或数字，测试和生产请分别创建。业务服务校验登录、房间准入和当前麦位后，使用 AppSecret 签发短期业务 Token。AppSecret 及管理凭证只能保存在服务端。

以下 .NET 控制台示例的两个命令行参数依次为网关 HTTPS 根地址和 AppID。联调时从进程环境变量 `CATRTC_ROOM_TICKET` 读取短期业务 Token 原文，不带 Bearer 前缀。正式接入请将 `GetTicketAsync` 替换为使用登录会话向业务服务取新票的异步函数。固定票只适用于短时联调，不要将票据写入命令行、日志或安装包。

网关使用独立源，例如 `https://rtc.example.com`，不带路径、用户信息、查询或片段，不跟随重定向。仅在隔离联调时显式传入 `allowInsecureDevelopment: true` 允许 HTTP 与 WS。SDK 从票面读取 `UserId`、`BusinessRoomId` 和 `party_voice` 或 `1v1_voice` 场景。网关负责验签、校验用户范围与实际权限。

~~~csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Keke.CatRTC.Net;
using Keke.CatRTC.Net.Protocol;

if (args.Length != 2) throw new ArgumentException("需要网关根地址和 AppID");
static Task<string> GetTicketAsync() => Task.FromResult(
    Environment.GetEnvironmentVariable("CATRTC_ROOM_TICKET")
    ?? throw new InvalidOperationException("缺少业务 Token"));

using var gateway = CatGatewayClient.FromBusinessToken(
    new Uri(args[0]), args[1], await GetTicketAsync());
await using var rtc = new CatRtcEngine(gateway);
var renewGate = new SemaphoreSlim(1, 1);

async Task<bool> RenewAsync()
{
    await renewGate.WaitAsync();
    try
    {
        if (gateway.UpdateBusinessToken(await GetTicketAsync()) && await rtc.RenewTokenAsync())
            return true;
        Console.Error.WriteLine("续期未生效，请核对当前会话和路由");
        return false;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"续期失败 {e.GetType().Name}");
        return false;
    }
    finally { renewGate.Release(); }
}
rtc.OnTokenPrivilegeWillExpire += () => _ = RenewAsync();
rtc.OnConnectionFatalError += (code, _) =>
    Console.Error.WriteLine($"RTC {code}");
rtc.OnTelemetryError += kind => Console.Error.WriteLine($"遥测异常 {kind}");
rtc.OnMediaSample += s => Console.WriteLine(
    $"{s.Role} muted={s.Muted} mode={s.AudioMode} tx={s.TxKbps:F1} rx={s.RxKbps:F1} kbps " +
    $"target={s.TxTargetKbps} state={s.NetworkState} ns={s.NsEnabled} concealed={s.ConcealedSamples} " +
    $"requested={s.RequestedChannels} sent={s.TxChannels} output={s.PlayoutChannels} fallback={s.ChannelFallback}");

// 沿用网关的音质档位。音乐和声卡档需要单声道上行时传 false。
if (!rtc.SetMusicStereoEnabled(true))
    throw new InvalidOperationException("请在进房前选择声道");
int result = await rtc.JoinRoomAsync(gateway.BusinessRoomId!);
if (result != CatErrorCode.Ok)
    throw new InvalidOperationException($"进房失败 {result}");

try
{
    Console.WriteLine("业务授权后输入 seat 上麦，open 开麦，mute 闭麦，down 下麦，quit 退房");
    while (Console.ReadLine() is string command && command != "quit")
    {
        bool ok = command switch
        {
            "seat" => await RenewAsync() && await rtc.SetRoleTypeAsync(CatRole.Broadcaster),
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

- **进房**默认是听众，自动订阅、播放远端音频，不打开麦克风。若要先检查路由，改用 `await gateway.FetchJoinConfigAsync(gateway.BusinessRoomId!)`。将同一应用、账号的 CatRTC 配置交给 `await rtc.JoinRoomAudioAsync(config)`，其他服务商转交对应引擎。两种入房方式选一种即可。启用房间加密时须同时传入密钥与盐。请勿记录完整配置或 Token。
- **上麦和开麦**分两步。先由业务服务授予麦位及麦克风发布权限，再调用 `seat` 对应的方法切换本地角色。仅当 `open` 返回 `true` 时才将界面更新为开麦。未获发布权限可能收到 `-5`。
- **闭麦和下麦**都停止采集并保持收听。闭麦保留麦位，可再次开麦。下麦取消发布并切回听众，宿主还需调用自己的业务接口释放麦位。服务端撤销发布权限后，需要重新获权、上麦、开麦。
- **仅关闭远端播放**可调用 `SetMuteAllRemoteAudioStreams(true)`，恢复时传 `false`。远端仍可被订阅和解码。
- **长会话**在进房前订阅 `OnTokenPrivilegeWillExpire`。收到提醒、麦位权限变化或业务票即将到期时，从业务服务取新票，先调用 `gateway.UpdateBusinessToken(newTicket)`，成功后再调用 `await rtc.RenewTokenAsync()` 换取媒体凭证。换票只接受同应用、用户、房间和场景，票面校验失败返回 false 并保留旧票。业务票的到期时间须由宿主独立跟踪。请串行处理取票请求，避免较早的响应覆盖新票。旧接口 `rtc.RefreshAuthInfo(newToken)` 仅接收同会话的媒体凭证。媒体重连由 LiveKit 管理。房间或密钥变化时应退房后重新进房。
- **已有接入**可以继续使用 `new CatGatewayClient(baseUri, appId, uid, tokenProvider)`，支持已有反向代理前缀。该模式下 `BusinessRoomId` 为空，`UpdateBusinessToken` 返回 false，续期由原回调提供新票。
- 事件可能在工作线程触发。更新界面时切回 UI 线程，避免阻塞回调。切房前等待 `LeaveChannelAsync()` 完成，最终释放引擎后再释放网关。

## 1.9.0 · 主播声卡和 3A

从 1.8.0 升级时先升级网关和水晶球，再更新 SDK 并重新编译宿主。沿用原有进房及麦位接口。

在上麦前选好系统设备。若声卡硬件已经完成降噪、回声和增益处理，适合使用耳机监听并请求直通。应用可在通话中修改处理偏好，不必重新进房。

~~~csharp
// 进房前选择专业编码档位
rtc.SetAudioProfile(CatAudioProfile.StudioDirect);
rtc.SetSoundCardMode("auto");

// 确认使用外接声卡和耳机后，可手动请求直通
bool accepted = rtc.SetSoundCardMode("direct");

// 声卡只提供采集时，改用软件处理。以下为另一种选择
rtc.SetSoundCardMode("processed");
rtc.SetAudio3A(aec: true, ans: true, agc: false);
~~~

- `auto` 仅在专业档、线路或数字输入以及耳机、线路或数字输出时启用直通。若设备只标为普通麦克风，明确请求 `direct` 且系统能确认是 USB 输入时也可直通。只连接 USB 播放设备、已知内置话筒、扬声器外放或输出类型不明均不满足直通条件。部分驱动隐藏 USB 控制器信息，此时采用软件处理。不要把线路输出接外放后开启直通。
- `SetSoundCardMode` 和 `SetAudio3A` 返回 true 只表示设置已受理。直通时跳过 SDK 的回声消除、降噪、自动增益及人声修饰，仍执行麦位权限、闭麦和伴奏混音。当前采集为单声道 PCM，伴奏和上行可双声道。系统驱动、硬件和编码仍可处理信号。
- 处理模式默认开启降噪，语音档默认开启 AGC。自动回声处理默认在耳机、听筒关闭。在外放和无法确认的输出上，即使请求关闭 AEC 也保留保护。持续周期信号可减轻神经降噪并暂停自动增益。持续、响亮且能量集中在单个频率的声音可能触发窄带抑制，须在实际设备验证误触发和残余反馈。
- 跟随系统默认设备时，SDK 定期检查实际端点变化，按原闭麦意愿和发布授权恢复。手动指定的输入不可用时只尝试原设备，避免擅自开启另一支麦克风。手动切换端点仍需先退房。
- 在 `OnMediaSample` 中核对 `SoundCardMode`、`ExternalInput`、`SoundCardDirect`、`AecEnabled`、`NsEnabled`、`AgcEnabled`。有采集帧时，`AgcEnabled` 表示当前链路是否启用了自动增益。静音或音乐保护期间即使暂时不提升音量，已启用的 AGC 仍显示为开启。直通时 AGC 关闭，`MusicDetected` 和 `FeedbackSuppressed` 因跳过检测而留空。无采集帧时，3A 和检测结果均留空。
- 在房间内调用 `rtc.PlayEffect("gift", wavPath, loops: 1, volume: 70)` 播放仅本端可听的短音效。支持 PCM16 单声道或立体声 WAV，8 至 96 kHz，最长 30 秒，最多同时 8 个键，-1 表示循环。用 `SetEffectVolume("gift", 40)` 或 `StopEffect("gift")` 调整或停止。文件解码同步执行，建议在非 UI 线程调用。下麦和房间关闭清理音效。

## 1.8.0 弱网保护与水晶球补报

- 无需更改入房接口。建议先升级网关，再更新 SDK 并重新编译宿主。应用仍使用同一 AppID 和业务房间 ID，AppSecret 仅用于服务端签发短期票据。
- 当发送速率至少为 16 kbps 且单个窗口重传占比达到 40%，或有上行流量且发送端选中 ICE 候选对的 RTT 达到 500 ms，编码预算立即进入 poor 档。继续使用媒体音设备和当前声道。连续六份含有效丢包测量的健康上行反馈才允许升一档。只测到较低 RTT 时保持保护。
- 使用网关的引擎将遥测与采播分开处理。单次通话内存队列最多等待 64 条，按采样顺序发送，临时网络错误和 HTTP 408、429、5xx 使用退避重试。每条最多尝试 32 次，约 45 秒后过期。退房时最多再给队列 5 秒。长时间离线、权限失效、强退进程或容量不足可能造成缺口。
- 排查时按应用、通话 ID 和 `sample_seq` 对齐样本。`sampled_at_ms` 是首次入队时终端的 Unix 毫秒时间，`upload_attempt` 从 1 起，重试或排队至少一秒的样本带 `replayed=true`。重试沿用序号与采集时间。终端时钟可能偏移，用量和账单以服务端记录为准。

## 1.7.0 应用隔离与迁移

- 业务房间 ID 最长 72 个 UTF-8 字节，保留前缀 `ca17.` 由平台使用。服务端签发业务 Token 时应将 `iss` 设为 AppID、`aud` 设为 `catrtc-join`，绑定 `sub`、`room_id`、`scene`、`can_publish` 和 `can_subscribe`。使用 HS256 和 AppSecret 的 UTF-8 原文签名，`iat`、`exp` 为整数 Unix 秒，有效期不超过 3600 秒。
- 请重新编译宿主和依赖会话类型的模块。原单应用构造函数继续支持原网关，接入开放平台应改为绑定 AppID 和 UID 的构造函数。切换应用或账号请先离房，再创建新网关和引擎。
- SDK 在取票、查询路由和上报降级时请求当前业务 Token，并校验网关返回的应用、用户和媒体会话信息。上报水晶球时使用换发的媒体凭证。请勿将两类 Token 写入日志或错误追踪。
- 业务侧仅使用逻辑房间 ID。跨应用可以复用相同房间 ID 和 UID，媒体房间由网关隔离。排障时请先在水晶球选择应用，再按逻辑房间 ID 和 UID 检索。
- 网关和信令默认要求 HTTPS 与 WSS。仅在隔离联调时可显式传入 `allowInsecureDevelopment: true`。若自行注入 HttpClient，请关闭自动重定向。
- 取票失败可能抛出异常。宿主应捕获异常并向业务服务核对授权，避免无限重试。切换路由、解除禁麦和重新上麦时始终以业务服务及 SFU 的当前授权为准。

## 按用户调音与屏蔽

~~~csharp
bool changed = rtc.SetRemoteUserVolume("1002", 25);
bool silenced = rtc.SetMuteRemoteAudioStream("1002", true);
bool restored = rtc.SetMuteRemoteAudioStream("1002", false);
~~~

调节只影响当前听众，取值是 0 至 100 的线性音量，默认 100。例中恢复后音量为 25。全局和个人静音任何一个为真都不播放该路，静音期间继续解码。操作返回 `false` 表示未入房、UID 无效、指向自己或音量超出范围。可以在收到音轨前设置，换轨、重连和设备恢复时沿用该房间的选择，离房时清空。

收到远端整轨静音信令时，SDK 清除该轨待播音频、本次采样的解码和渲染电平。若该 UID 没有其他活动音轨，下一次 `RemoteAudio` 采样的帧数为 0，电平与声道数为空。`RemoteAudio.Muted` 只表示当前听众的播放静音设置。远端恢复发布不会覆盖听众设置。仅关人声、继续推送伴奏时仍采样该音轨。

## 授权与重连

- 网关每次取票、查询路由、上报连接失败时都会调用 `BusinessTicketProvider`，通过 HTTPS 发送短期业务票。水晶球使用 RTC 票据。开发联调的 `developmentSeat` 只在未配置业务票的隔离网关生效。
- 监听 `OnRecoveryStateChanged` 区分重连和设备恢复。网络故障优先使用 LiveKit 原生重连。连接超时、信令断开、媒体失败等明确的临时断连在配置网关后会尝试重新取票，限时 30 秒。离房、踢出或重复身份不触发重入。房间或发言权限变更后不能依靠旧的开麦指令恢复。
- `PreferredRegion` 在签票请求中对应 `preferred_region`，已存在的房间仍沿用网关绑定。可从 `CatRtcConfig.Region` 和 `NodeId` 查看签票结果，旧网关返回空值。请勿在客户端拼接节点地址。
- 成功遥测返回 `data.rejoin_required=true`，或者原生重连期间网关确认同房有新版 CatRTC 路由时，引擎合并并发请求，向原网关重新取票。仅接受当前用户、当前房间且满足版本要求的授权。自动恢复沿用通话标识和首次测量，重新检查麦位权限，保留闭麦和下麦操作。原生失联和换票期间停止采集、丢弃本地发送队列。恢复时仅重新打开此前已成功开麦、且当前仍有授权及开麦意愿的会话。重连中可闭麦或下麦。只需关闭人声时调用 `SetMuteLocalMicIgnoreMusic(true)`，这项选择也会跨设备重建和自动重连保留。收到 `Reconnected` 后再尝试新的开麦操作。重新建连可能短时中断语音。旧网关未返回迁移指令时仍支持断线恢复。
- `ReportFallbackAsync(config, errorCode, detail)` 附带当前路由版本。订阅 `OnRoomRouteChanged` 后，每 10 秒检查新路由。网关已标识媒体节点时，同服务商迁移由引擎自动处理。原生重连期间每 2 秒检查一次。需要宿主处理的更高版本路由通过事件通知，再由宿主调用 `FetchRouteAsync(uid, roomId)` 核对房间和 `FetchJoinConfigAsync` 获取新配置。请求超时不触发自行选点。
- 双引擎宿主使用 `CatRtcDualEngineRouter` 依次调用 `JoinRoomAsync`、`HotSwitchProviderAsync` 和 `LeaveRoomAsync`。只在网关确认更新的 `RouteVersion` 时更换引擎。将切换后的有效麦位和用户闭麦选择传给路由器。重复通知不会反复重进，过期或跨房间的切换返回 `-1`。另一服务商的适配由宿主提供。

## 媒体音与设备

房间使用 **WASAPI 共享模式**，默认输入和输出均按 Windows 的 `Role.Multimedia` 选择。入房前可通过 `EnumerateInputDevices()`、`EnumerateOutputDevices()` 获取活动设备，选择共享模式输入并调用 `SetInputDevice(id, WindowsAudioDriverType.WasapiShared)` 和 `SetOutputDevice(id)`。手动切换设备需先退房。WASAPI 端点中断时 SDK 尝试重新打开播放设备，并检查麦位、用户当前开闭麦选择和发布权后再恢复采集。已指定设备时只尝试同一设备。即使设备没有报告异常，SDK 也会检查采集和播放回调是否推进。两个连续的半秒观察窗没有回调时尝试重建。数字静音和播放补零均算作正常回调。调度明显迟到时重新观察。恢复事件确认了设备回调，实际硬件听感仍需现场验证。失败时检查 1002，避免反复自动开麦。

- 在 Windows 隐私设置中允许桌面应用使用麦克风。进房需要有效输出设备，开麦还需要可用输入设备。遇到 `1001` 检查权限，遇到 `1002` 检查设备状态、占用和音频格式。
- 房间内以 48 kHz PCM 处理人声和伴奏，本机的共享端点格式取决于设备。手工创建配置时默认使用 `MusicStereo`。需要覆盖网关档位时，在进房前调用 `rtc.SetAudioProfile(CatAudioProfile.MusicStereo)`。
- **共享外放路径启用 WebRTC 回声消除（AEC）。** 以送往输出端的最终单声道或双声道混音为参考，丢弃过期参考。后级在 180 ms 内搜索残留回声的延迟，只有远端占主导且相关性强时才衰减残留。近端说话时快速释放衰减。系统用多帧播放参考跟踪最多四条反射路径。检测到双讲且近端声音持续被过度压低时，从麦克风帧减去匹配的延迟播放分量，再根据实测衰减与对齐后的处理结果平滑混合。参考过期后清除保护状态。耳机和听筒默认旁路 AEC。语音和音乐档对麦克风使用 WebRTC 自适应降噪，随后运行本地 RNNoise 神经网络。每帧 480 个单声道样本，按语音概率和近端能量与对齐后的原声混合，增加 10 ms 算法延迟。模型无法加载时保留 WebRTC 降噪。SDK 未额外开启 WebRTC 自动增益和高通滤波。RNNoise 自带的高通预处理仍然生效。伴奏在处理后混入，确认声卡直通时才旁路 AEC 和降噪。蓝牙设备的实际模式和音质取决于系统、驱动和设备。

## 弱网与恢复

上麦后自动使用新鲜的发送端 RTCP 反馈。上行丢包达到 3% 或上行往返时延达到 250 ms，连续两次从正常转为受限。丢包达到 10% 或时延达到 500 ms，立即转为较差。

从 1.6.0 起，即使重传成功使 RTCP 显示零丢包，引擎也会评估本地发送成本。只有同一发送源相邻统计的发送速率至少 16 kbps、重传字节增量有效时，才计算 `TxRetransmitKbps / TxKbps`。连续两窗均达到 18% 时最多使用受限档，均达到 25% 时最多使用较差档。1.8.0 起单窗重传占比达到 40% 也可立即触发较差档。恢复时需要连续六个新鲜健康的上行 RTCP 窗，每次升一档。重传或发送端 ICE 保护生效后，在有重传测量的窗口中占比还需低于 8%，直到恢复正常档。缺少重传观测时沿用 RTCP 规则。单独收到重传观测可以降档，不能升档。接收方的补偿、丢包或 ICE 往返时延都不会触发上行调档。

调整作用于当前 RTP 发送器，不重发轨道，不改变声道或音频设备。采集仍以 48 kHz 处理。

| 音质档位 | 正常 good | 受限 strained | 较差 poor |
| --- | ---: | ---: | ---: |
| VoiceChat | 48 | 36 | 24 |
| MusicStereo | 128 | 96 | 64 |
| StudioDirect | 192 | 144 | 96 |

表中单位为 kbps，表示编码目标上限。开销、冗余和变长编码会使 RTP 实测值与目标不同。加密语聊房禁用 RED 封装，保留 Opus 带内纠错协商。此限制由固定版本的 LiveKit 原生发布器在加密时执行。单连接模式会为 Opus 提议 NACK，只有服务端也接受时才请求重传。重传能否赶上播放时间受网络延迟和缓冲影响。未加密房可请求 RED，实际策略由双方协商决定。接收端由 WebRTC 处理抖动与丢包补偿。补偿采样数无法证明某一特定的冗余或纠错算法生效。

接收端由 NetEq 持续调整缓冲。每个订阅独立观察网络抖动、补偿样本和 NACK。同一窗口出现至少 90 ms 抖动和 4,800 个补偿样本，或连续两次达到以下任一条件时，将该轨的最小缓冲提高 40 ms，上限 120 ms。连续五次恢复正常降低 40 ms，降至零时解除下限。

- 抖动达到 30 ms。
- 本周期补偿达到 1,440 个样本。
- 收到的音轨需要请求重传，且本周期补偿达到 480 个样本。

下限请求不代表实测延迟。实际值请用接收方的缓冲指标核对。服务端的重传预算需在兼容媒体节点启用。服务端重传预算与客户端编码目标分别生效。评估带宽时，`TxKbps` 已包含 RTP 负载重传，不能再加 `TxRetransmitKbps`。

在 Windows x64 宿主中先初始化 CatRTC，避免提前调用 LiveKit 原生方法或为其注册其他 DLL 解析器。SDK 使用独立文件名的扩展运行库。未能加载扩展时沿用上游运行库和初始档位，不上报未经读回的码率。此时 NetEq 仍运行，额外的缓冲下限和扩展网络指标不可用。如果网络状态变化但缺少目标，请检查发布目录、进程架构与加载顺序。

## 伴奏与人声处理

获得麦位授权且开麦成功后执行以下示例。人声与伴奏共用同一条麦克风轨，听众可以用按用户调音接口控制两者的总音量。

~~~csharp
rtc.AdjustAudioMixingPlayoutVolume(35);
rtc.AdjustAudioMixingPublishVolume(70);
int status = await Task.Run(() => rtc.PlayBackgroundMusic("song.wav", loopCount: -1));
if (status != CatErrorCode.Ok) throw new InvalidOperationException($"伴奏启动失败 {status}");
rtc.SetVoiceEffect(CatVoiceEffect.Bright);
rtc.SetReverb(CatReverb.Room);
rtc.SetInEarMonitoringVolume(30);
bool listening = rtc.EnableInEarMonitoring(true);
~~~

- 支持本地 PCM16 WAV 文件，单声道或双声道，8 至 96 kHz，最长 10 分钟。预解码为 48 kHz 双声道，约需 11 MiB/分钟。建议在后台执行文件加载。播放一次传 1，无限循环传 -1。缺失文件、格式或参数错误返回 -2，未进房返回 -1，未成功开麦或发布权失效返回 -5。
- `PauseAudioMixing()` 暂停，`SetAudioMixingPositionMs(30000)` 跳到第 30 秒，`GetAudioMixingPositionMs()` 获取本轮进度，`ResumeAudioMixing()` 恢复，`StopAudioMixing()` 停止。本地与推流音量独立，范围 0 至 100，默认各 80。已在播放设备或网络队列中的少量样本可能延迟消失。
- `SetMuteLocalMicIgnoreMusic(true)` 只关人声并清除混响尾音，伴奏继续推送，采集设备仍打开。传 false 恢复人声。若需停止采集和所有上行，等待 `SetMicrophoneMutedAsync(true)`，本地伴奏继续播放。取消授权或下麦后，伴奏和耳返都停止。
- 人声先做回声处理，再经变声和混响，最后混入伴奏。用 `CatVoiceEffect.Original` 恢复原声，另有 `Bright` 和 `Deep`。混响有 `CatReverb.Off`、`Room`、`Hall`。耳返仅在开麦且 Windows 明确识别耳机时可用，默认关闭，音量范围 0 至 100。返回 false 时请检查设备。仅关闭耳返请传 `EnableInEarMonitoring(false)`。
- `OnMediaSample` 增加 `BgmState`、`BgmPositionMs`、`BgmLocalVolume`、`BgmPublishVolume`、`BgmPublishing`、`VoiceEffect`、`Reverb` 和 `EarMonitoring`。仅关人声时 `Muted` 为 true，人声采集与音量为空，此时仍可能有上行码率。`BgmPublishing` 表示本周期有非零增益伴奏帧实际混入发布轨。

## 声道协商和验收

- `VoiceChat` 固定单声道。`MusicStereo` 与 `StudioDirect` 默认请求 48 kHz 双声道，单声道麦克风保持居中。只需要单声道上行时，在 `JoinRoomAudioAsync` 前调用 `rtc.SetMusicStereoEnabled(false)`。下次进房前可传 true 恢复。房间内修改返回 false。
- 网关通过 `catrtc_config.stereo_supported` 声明本次授权支持双声道。使用 `FetchJoinConfigAsync` 可自动解析，手动创建配置时仅在服务端明确确认后设置 `StereoSupported = true`。兼容 SFU 需在发布和更新 `catrtc-music-stereo` 麦克风音轨时保留立体声能力。能力缺失或为 false 时，上行将左右声道等权下混。音乐档的本地监听和远端订阅仍保留双声道处理。刷新 Token 不改变当前轨，重新取票并建房间连接时按新授权选择声道。
- `OnMediaSample` 的 `RequestedChannels` 是请求值，`TxChannels` 是本周期编码器实际接收的 PCM 声道数。`ChannelFallback` 为 `server` 表示请求双声道而服务端未声明支持。其他端报告 `capture` 表示采集或处理链降级，`negotiation` 表示媒体协商已确认回落。主动选单声道时无降级原因。无上行帧时不报 `TxChannels`。
- `RemoteAudio` 按 UID 提供 `RxChannels`，有解码帧才报告实际回调的 PCM 布局。`PlayoutChannels` 根据已收到渲染回调的 WASAPI 输出端点混音格式上报，未知、无设备或超过两声道时省略。双声道回调可能含两路完全相同的数据，设备格式也无法说明扬声器的实际听感。
- 端到端验收要在远端区分左右声道。测试使用左 700 Hz、右 1900 Hz。启动本地兼容 SFU 后，设置 `CATRTC_REQUIRE_STEREO=1` 运行 `SelfChecks --room-smoke` 校验双向分离度。未设置时测试模拟未声明能力的授权，检查双方下混后仍可听到两种频率。测试使用注入音源和输出，实机外放与耳机仍需单独验收。

## 水晶球与本地诊断

传入 `CatGatewayClient` 后，引擎使用当前房间 Token 以 Bearer 方式向 `v2/rtc/telemetry` 依次发送 `join`、周期性 `stats` 和 `leave`。无网关的 `new CatRtcEngine()` 仍可用业务下发的配置进房并接收本地快照，不会自动上传。采样目标间隔约一秒，网络或状态切换可能导致间隔变长。

**1.9.1 连接核对**　建议先升级网关和水晶球。SDK 自动在入房、统计和离房时记录本地 LiveKit 参与者的 `ParticipantSid`（`participant_sid`），未知时省略。重连可能产生新 SID，待补报的旧样本保留原 SID。同一通话可包含多次连接。在水晶球的「通话调查」查看对应 SID 的服务端结束记录，结合后续连接判断是否重新入房。程序被强制关闭时可能没有客户端离房事件。

每次显式进房生成新的随机 `CallId`，对应 `call_id`。自动恢复期间保持不变，也不会额外上报离房。每条事件含 `SampleSeq`（`sample_seq`），从进房事件的 1 开始递增，断网时允许缺号。需要按运营商分析时，宿主可在取得授权后设置 `CatGatewayClient.Carrier`。只提供品牌名，最多 48 个 UTF-8 字节。默认省略 `carrier`，SDK 不读取 SIM，也不推测运营商。

- `JoinMs`（`join_ms`）和 `FirstAudioMs`（`first_audio_ms`）均从 SDK 开始连接计时，分别到首次连上媒体房、首次收到非空远端解码帧。后者包含等待对方开麦的时间，静音帧也计入。两个值使用单调时钟，自动重连不重置。首帧前省略后者。
- `ReconnectCount`（`reconnect_count`）累计已完成的媒体重连，排除首次连接、刷新凭证和单独重建设备。
- `EmittedSamples`（`emitted_samples`）为本周期各接收流 `jitterBufferEmittedCount` 增量之和，与补偿计数使用相同接收轨和时间窗。统计补偿比例时，只累加两个字段齐全且分母为正的配对记录，用补偿总数除以输出总数。首窗、换轨、计数回退或运行库缺少实测值时省略分母。

| 核对项 | 读数含义 |
| --- | --- |
| 角色、静音与电平 | 按房间、UID、时间段对照 `OnMediaSample`。上麦后可以保持闭麦。开麦说话时查看 `AudioLevel`（0–100）和上行码率。 |
| 设备与路由 | `AudioMode` 为 `WASAPI_SHARED_MULTIMEDIA` 时表示共享媒体路径。`Input` 和 `Route` 反映可识别的端点类别。`SampleRateHz` 为系统共享混音格式的采样率，采集期间取输入，否则取输出。 |
| 回声消除 | 开麦时查看 `AecEnabled`。仅当回声处理器工作且收到新鲜播放参考时为 true。旁路或参考中断时为 false，未发布时为空。`AudioLevel` 取自发送前的处理结果。 |
| 发送策略 | `TxTargetKbps` 对应 `tx_target_kbps`，取发送器读回值。对照实际 `TxKbps`。新反馈驱动的 `NetworkState` 对应 `network_state`，缺测留空。`UplinkRttMs` 仅用于本地诊断。 |
| 降噪与丢包补偿 | `NsEnabled` 对应 `ns_enabled`，未采集人声时为空。`ConcealedSamples` 对应 `concealed_samples`，为当前周期各有效接收流实际补偿的样本数增量。首个窗口、计数回绕或数据不完整时为空。 |
| 神经降噪 | `NeuralNsEnabled` 对应 `neural_ns_enabled`。本周期麦克风帧经 RNNoise 处理时为 true，旁路时为 false，没有采集或人声静音时留空。模型内部可跳过静音帧推理。 |
| 抖动缓冲 | `JitterBufferMs` 和 `JitterTargetMs` 对应 `jitter_buffer_ms`、`jitter_target_ms`。将本周期实际与目标缓冲累计时长分别除以发出样本增量，按各轨样本量加权，单位为毫秒。没有发出样本时留空。 |
| 重传 | `TxRetransmitKbps` 对应 `tx_retransmit_kbps`，根据发送方重传字节差分计算。`RxNackCount` 对应 `rx_nack_count`，为接收方本周期发出的 NACK 报告总数。不能用它代替实际补回的包数。换轨、计数回绕或底层未提供时留空。 |
| 网络 | 收发码率按 RTP 字节增量计算。上行丢包取远端反馈，下行丢包按接收与丢失包增量计算。RTT 优先取选中候选对，抖动优先取接收端。首次采样、静音、换轨或统计不可用时，部分字段可能为空，不应补零。 |
| 声道 | 对照 `requested_channels`、`tx_channels`、`remote_audio[].rx_channels`、`playout_channels` 和 `channel_fallback`。例如服务端未声明能力时，音乐档可出现请求 2、上行 1、远端回调 2、降级原因 `server`。 |
| 伴奏与人声 | 用 `bgm_state`、`bgm_position_ms` 查看进度，以 `bgm_publishing` 核实伴奏是否进入发布轨。仅关人声时可同时出现 `muted=true` 和 `bgm_publishing=true`。 |
| 原始采集 | `CaptureLevel` 为回声消除前电平，`AudioLevel` 为处理后电平。未取得原始样本时保留空值。低于约 −60 dBFS 的信号会显示为 0。排查无声时请同时查看处理前后电平、远端解码帧和丢包补偿，避免将低电平当作断流。 |
| 逐用户接收 | `OnMediaSample` 回调中的 `RemoteAudio` 按 UID 汇总各轨本周期的 PCM 帧数和解码电平，并附有效静音状态、个人音量。水晶球每次发送最多 64 个用户。静音时解码电平仍可非零。 |
| 本地播放 | 每用户 `RenderedFrames` 与 `RenderedLevel` 统计调节音量后进入混音器的贡献。顶层同名字段反映设备回调实际读取的混音，排除补零。播放计量仅在本地，输出设备是否实际发声仍需听测。 |

联调时让各端轮流说话，核对发送端采集、上行以及接收端下行、解码、播放和实际听感。逐端执行闭麦、重开、下麦和重新上麦，观察对应方向变化及反向收听是否持续。多人的下行码率是汇总值，应结合逐轨回调排查。收到 `OnTelemetryError` 时检查统计可用性、网关响应和凭证。

### 回声与音质验收

1.9.3 沿用 1.9.2 的双声道外放保护。左右声道相位相反时，简单取平均可能让参考信号消失。SDK 会给残余回声和双讲保护模块选取单侧参考。实际播放和原生 WebRTC 回声消除仍使用原始声道。无需修改宿主 API 或重新配置 1.9.1 网关。

Windows x64 自动测试用延迟和反射路径模拟外放回声，分别测量回声衰减、近端独讲和双讲的人声变化。双讲测试还会独立检查输出中的远端相关分量和静音后的残留。强外放测试按秒检查独立近讲、带回声双讲和仅有回声的情况。远端声音接近满幅时，引擎会结合多帧延迟相关性判断是否需要保护较轻的近端讲话。实际设备上建议用两台分隔的终端轮流说话、再同时说话。检查远端回传声、近端吞字和音乐动态。请在目标声卡、扬声器和驱动组合上另做听测，避免叠加宿主的第二套回声消除。

## 版本迁移

1. 更新包版本，清理旧发布目录，重新还原并发布。移除手动复制的旧 `catrtc_ffi.dll`，使用 NuGet 提供的 LiveKit 原生运行库。
2. 改用有效的在线会话配置。需要确认开闭麦结果时，使用具体类型 `CatRtcEngine` 的 `SetMicrophoneMutedAsync`。兼容接口 `SetMuteLocalAudioStream` 不返回异步结果。注入网关后无需重复手工上报。
3. 从 1.1.0 升级时检查网关的双声道能力和开闭麦逻辑。要保留原有单声道上行，可在进房前调用 `SetMusicStereoEnabled(false)`。房间已支持本地 WAV 伴奏、变声、混响和耳返。ASIO、WASAPI 独占和进程内录仍仅用于独立离线组件，房间引擎的相关兼容接口可能返回 `CatErrorCode.Unsupported`、`false` 或不执行操作。

[三端接入与版本说明](https://qssisok.github.io/catrtc-ios-sdk/) · [提交问题](https://github.com/qssisok/catrtc-windows-sdk/issues)

## 从源码构建

在仓库根目录使用 Python 3.12 运行 `python NativeAudio/prepare.py artifacts/native Keke.CatRTC.Net.1.9.8.nupkg`，从已下载的版本包恢复原生库并校验 SHA-256。省略最后一个参数时使用已认证的 GitHub CLI 下载锁定的构建产物，过期后改从对应 Release 恢复。再执行 `dotnet pack CatRTC.Net.csproj -c Release -o artifacts`。

[原生构建流程](.github/workflows/native-audio.yml) 固定了上游 LiveKit 提交、Rust 工具链、WebRTC 压缩包和 [Xiph RNNoise v0.1](https://github.com/xiph/rnnoise/tree/v0.1) 源码校验值。模型编译在独立的本地库内，无需运行时下载。`NativeAudio/` 包含修改源码、构建和校验脚本。NuGet 的 `build-spec/` 和 `licenses/` 包含对应代码、构建信息和第三方许可。`osx-arm64` 运行库仅供相同 .NET 媒体核心联调，Windows 端点仍须在 Windows 上验证。

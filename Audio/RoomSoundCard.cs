using NAudio.CoreAudioApi;
using System.Runtime.InteropServices;

namespace Keke.CatRTC.Net.Audio;

internal sealed record CapturePreferences(string Mode = "auto", bool? Aec = null, bool Ans = true, bool? Agc = null)
{
    // USB on its own could equally be a headset. Only a line/digital input is
    // unambiguous in auto mode. An explicit direct request may also use a USB mic.
    internal CapturePolicy Resolve(CatAudioProfile profile, string? input, string? output, bool usb)
    {
        bool line = input is "line" or "spdif";
        bool external = line || usb;
        bool isolated = output is "headphones" or "line" or "spdif";
        bool direct = isolated && external && (Mode == "direct" ||
            Mode == "auto" && line && profile == CatAudioProfile.StudioDirect);
        bool protect = !isolated && output != "earpiece";
        return new CapturePolicy(Mode, external, direct, protect,
            !direct && (protect || (Aec ?? output is "line" or "spdif")),
            !direct && Ans, !direct && (Agc ?? profile == CatAudioProfile.VoiceChat));
    }
}

internal sealed record CapturePolicy(string Mode, bool External, bool Direct, bool Speaker, bool Aec, bool Ans, bool Agc)
{
    internal RoomEchoCanceller? Create(int channels) =>
        Direct ? null : new RoomEchoCanceller(Aec, channels, Ans, Agc, Speaker);

    internal CaptureDiagnostics? TakeDiagnostics(bool measured, RoomEchoCanceller? dsp)
    {
        if (!measured) return null;
        // Direct capture bypasses the detector. A missing observation is distinct
        // from running the detector without a music or feedback event.
        if (Direct) return new CaptureDiagnostics(External, true, false, false, false, false, null, null);
        if (dsp == null) return null;
        // AGC can temporarily hold gain at unity while the stage remains enabled.
        return new CaptureDiagnostics(External, false, dsp.Active, dsp.SuppressionActive, Agc,
            dsp.TakeNeuralStatus() == true, dsp.TakeMusic(), dsp.TakeFeedback());
    }
}

internal readonly record struct CaptureDiagnostics(bool External, bool Direct, bool Aec, bool Ans, bool Agc,
                                                 bool Neural, bool? Music, bool? Feedback);

internal sealed partial class CatRoomAudio
{
    private readonly object _processing = new();
    private CapturePreferences _preferences = new();
    private CapturePolicy? _policy;
    private CatAudioProfile _profile;
    private bool _usbCapture;
    private bool _measured;
    private string? _activeOutputId, _activeInputId;

    // Never use localized endpoint names for device classification. Never include
    // controller/endpoint IDs in the telemetry payload.
    private static bool IsUsb(MMDevice device)
    {
        try
        {
            var props = device.Properties;
            foreach (var key in new[] { PropertyKeys.PKEY_Device_ControllerDeviceId, PropertyKeys.PKEY_Device_InstanceId })
            {
                if (!props.Contains(key) || props[key]?.Value is not string id) continue;
                if (id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch (COMException) { }
        return false;
    }

    // Poll on the existing continuity watcher, never on a WASAPI callback.
    // Pinned inputs must never silently migrate to the laptop's built-in mic.
    public bool EndpointChanged(string? inputId, string? outputId)
    {
        lock (_lifecycle)
        {
            if (_disposed) return false;
            try
            {
                if (_output != null && string.IsNullOrWhiteSpace(outputId))
                {
                    using var dev = Endpoint(DataFlow.Render, null);
                    if (dev.ID != _activeOutputId || FormFactor(dev) != _route) return true;
                }
                if (_capture != null && string.IsNullOrWhiteSpace(inputId))
                {
                    using var dev = Endpoint(DataFlow.Capture, null);
                    if (dev.ID != _activeInputId || FormFactor(dev) != _input) return true;
                }
                return false;
            }
            catch (Exception e) when (e is COMException or InvalidOperationException) { return true; }
        }
    }

    public bool ConfigureProcessing(CapturePreferences preferences)
    {
        lock (_lifecycle)
        {
            if (_disposed) return false;
            if (_preferences == preferences) return true;
            if (_capture != null) InstallProcessing(preferences);
            _preferences = preferences;
            return true;
        }
    }

    private void InstallProcessing(CapturePreferences preferences)
    {
        var policy = preferences.Resolve(_profile, _input, _route, _usbCapture);
        var next = policy.Create(_playout.WaveFormat.Channels);
        RoomEchoCanceller? old;
        lock (_processing)
        {
            old = _playout.Echo;
            _playout.Echo = next;
            _policy = policy;
            _measured = false;
            _playout.SetDirect(policy.Direct);
        }
        old?.Dispose();
    }

    public CaptureDiagnostics? TakeDiagnostics()
    {
        lock (_processing)
        {
            var diagnostics = _policy?.TakeDiagnostics(_measured, _playout.Echo);
            _measured = false;
            return diagnostics;
        }
    }
}

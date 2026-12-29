using LiveKit.Rtc;
using System.Threading.Channels;

namespace Keke.CatRTC.Net.Audio;

// Fixed pool and bounded backlog. WASAPI never waits on WebRTC or retains an SDK buffer.
internal sealed class CapturePump
{
    private readonly Channel<short[]> _pool = Channel.CreateBounded<short[]>(8);
    private readonly Channel<(short[] Samples, int Epoch)> _ready = Channel.CreateBounded<(short[], int)>(8);
    private readonly RoomMusic _music;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _sender;
    private int _active = 1;
    private long _callbacks;
    internal long Callbacks => Interlocked.Read(ref _callbacks);
    private readonly TaskCompletionSource<bool> _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<bool> FirstFrame => _firstFrame.Task;

    public CapturePump(AudioSource source, RoomMusic music, Action<Exception> failed)
    {
        _music = music;
        for (int i = 0; i < 8; ++i) _pool.Writer.TryWrite(new short[480]);
        _sender = Task.Run(async () =>
        {
            var frame = AudioFrame.Create(48000, source.NumChannels, 480);
            try
            {
                await foreach (var (data, epoch) in _ready.Reader.ReadAllAsync(_stop.Token))
                {
                    if (!Active) break;
                    bool mixed = music.Mix(data, epoch, frame.DataMutable);
                    _pool.Writer.TryWrite(data);
                    if (!Active) break;
                    await source.CaptureFrameAsync(frame).ConfigureAwait(false);
                    if (Active) music.Accepted(source.NumChannels, mixed);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception e) { if (Volatile.Read(ref _active) != 0) failed(e); }
        });
    }

    public void Enqueue(short[] data)
    {
        if (!Active || data.Length != 480) return;
        Interlocked.Increment(ref _callbacks);
        if (!_pool.Reader.TryRead(out var copy)) return;
        int epoch = _music.VoiceEpoch;
        data.CopyTo(copy, 0);
        if (_ready.Writer.TryWrite((copy, epoch))) _firstFrame.TrySetResult(true);
        else _pool.Writer.TryWrite(copy);
    }

    public bool Active => Volatile.Read(ref _active) != 0;
    public void Block()
    {
        Interlocked.Exchange(ref _active, 0);
        _firstFrame.TrySetResult(false);
    }

    public async Task StopAsync()
    {
        Block();
        _stop.Cancel();
        _ready.Writer.TryComplete();
        await _sender.ConfigureAwait(false);
        _stop.Dispose();
    }
}

internal sealed class RoomReceiver : IDisposable
{
    private readonly AudioStream _stream;
    private readonly IRoomAudio _audio;
    private readonly object _gate = new();
    private bool _closed;
    private bool _publicationMuted;
    private int _period;
    private Action? _decoded;
    private long _frames;
    private int? _level, _channels;
    public readonly RemoteAudioTrack Track;
    public readonly RemoteTrackPublication Publication;
    public readonly string Uid;
    public RoomReceiver(RemoteAudioTrack track, RemoteTrackPublication publication, string uid,
        IRoomAudio audio, Action<Exception> failed, Action decoded)
    {
        _decoded = decoded;
        Track = track;
        Publication = publication;
        _publicationMuted = publication.IsMuted;
        Uid = uid;
        _audio = audio;
        _stream = new AudioStream(track, 48000, (uint)audio.Output.WaveFormat.Channels, frameSizeMs: 10, capacity: 10);
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var item in _stream) Receive(item.Frame);
            }
            catch (Exception ex) { lock (_gate) if (!_closed) failed(ex); }
        });
    }

    // Keep consuming AudioStream during mute so reopening cannot drain a queue of old PCM.
    // This state belongs to the publication, independently of the listener's UID controls.
    internal bool SetPublicationMuted(bool? signaled = null)
    {
        lock (_gate)
        {
            bool muted = signaled ?? Publication.IsMuted;
            if (_closed || muted == _publicationMuted) return false;
            _publicationMuted = muted;
            Interlocked.Increment(ref _period);
            _frames = 0;
            _level = _channels = null;
            _audio.Output.Remove(Publication.Sid);
            return true;
        }
    }

    private void Receive(AudioFrame frame)
    {
        var period = Volatile.Read(ref _period);
        var pcm = frame.Data;
        if (pcm.IsEmpty) return;
        int level = CatRoomAudio.Level(pcm);
        lock (_gate)
        {
            if (_closed || period != _period || _publicationMuted || Publication.IsMuted) return;
            // Silence is decoded audio too. Timestamp the callback before speaker or mute filtering.
            _decoded?.Invoke();
            _decoded = null;
            _channels = frame.NumChannels is 1 or 2 ? frame.NumChannels : null;
            _audio.ObserveDecoded(Uid, pcm, frame.NumChannels);
            _frames += frame.SamplesPerChannel;
            _level = Math.Max(_level ?? 0, level);
            if (_audio.Playing) _audio.Output.Push(Publication.Sid, pcm, Uid);
        }
    }
    public (long Frames, int? Level, int? Channels) Take()
    {
        lock (_gate)
        {
            var result = _closed || _publicationMuted || Publication.IsMuted
                ? default : (_frames, _level, _channels);
            _channels = null;
            _frames = 0;
            _level = null;
            return result;
        }
    }
    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _audio.Output.Remove(Publication.Sid);
        }
        _stream.Dispose();
    }
}

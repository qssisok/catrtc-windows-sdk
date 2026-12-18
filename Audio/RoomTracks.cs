using LiveKit.Rtc;
using System.Threading.Channels;

namespace Keke.CatRTC.Net.Audio;

// Fixed pool and bounded backlog. WASAPI never waits on WebRTC or retains an SDK buffer.
internal sealed class CapturePump
{
    private readonly Channel<short[]> _pool = Channel.CreateBounded<short[]>(8);
    private readonly Channel<short[]> _ready = Channel.CreateBounded<short[]>(8);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _sender;
    private int _active = 1;
    private readonly TaskCompletionSource<bool> _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<bool> FirstFrame => _firstFrame.Task;

    public CapturePump(AudioSource source, Action<Exception> failed)
    {
        for (int i = 0; i < 8; ++i) _pool.Writer.TryWrite(new short[480]);
        _sender = Task.Run(async () =>
        {
            var frame = AudioFrame.Create(48000, 1, 480);
            try
            {
                await foreach (var data in _ready.Reader.ReadAllAsync(_stop.Token))
                {
                    if (!Active) break;
                    data.AsSpan().CopyTo(frame.DataMutable);
                    _pool.Writer.TryWrite(data);
                    if (!Active) break;
                    await source.CaptureFrameAsync(frame).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception e) { if (Volatile.Read(ref _active) != 0) failed(e); }
        });
    }

    public void Enqueue(short[] data)
    {
        if (Volatile.Read(ref _active) == 0 || data.Length != 480 || !_pool.Reader.TryRead(out var copy)) return;
        data.CopyTo(copy, 0);
        if (_ready.Writer.TryWrite(copy)) _firstFrame.TrySetResult(true);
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
    private long _frames;
    private int? _level;
    public readonly RemoteAudioTrack Track;
    public readonly RemoteTrackPublication Publication;
    public readonly string Uid;
    public RoomReceiver(RemoteAudioTrack track, RemoteTrackPublication publication, string uid,
        IRoomAudio audio, Action<Exception> failed)
    {
        Track = track;
        Publication = publication;
        Uid = uid;
        _audio = audio;
        _stream = new AudioStream(track, 48000, 1, frameSizeMs: 10, capacity: 10);
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var item in _stream) Receive(item.Frame);
            }
            catch (Exception ex) { lock (_gate) if (!_closed) failed(ex); }
        });
    }

    private void Receive(AudioFrame frame)
    {
        var pcm = frame.Data;
        if (pcm.IsEmpty) return;
        int level = CatRoomAudio.Level(pcm);
        lock (_gate)
        {
            if (_closed || Publication.IsMuted) return;
            _frames += pcm.Length;
            _level = Math.Max(_level ?? 0, level);
            if (_audio.Playing) _audio.Output.Push(Publication.Sid, pcm, Uid);
        }
    }
    public (long Frames, int? Level) Take()
    {
        lock (_gate)
        {
            var result = (_frames, _level);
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

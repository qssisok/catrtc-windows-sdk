using System.Threading.Channels;

namespace Keke.CatRTC.Net.Protocol;

/// <summary>One FIFO per call, independent of the receiver, capture and sampling loops.</summary>
internal sealed class TelemetryOutbox
{
    internal readonly record struct Delivery(long SampledAtMs, int Attempt, bool Replayed);
    private sealed record Entry(long At, long Started, Func<Delivery, CancellationToken, Task> Send, Action Failed);
    private readonly Channel<Entry> _queue;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private readonly Func<long> _clock;
    private readonly Func<int, CancellationToken, Task> _backoff;

    internal TelemetryOutbox(Func<long>? clock = null, Func<int, CancellationToken, Task>? backoff = null)
    {
        _clock = clock ?? (() => Environment.TickCount64);
        _backoff = backoff ?? Task.Delay;
        _queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            AllowSynchronousContinuations = false
        }, dropped => dropped.Failed());
        _worker = Task.Run(DrainAsync);
    }

    internal void Enqueue(Func<Delivery, CancellationToken, Task> send, Action failed)
    {
        if (!_queue.Writer.TryWrite(new Entry(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _clock(), send, failed)))
            failed();
    }

    private static bool Transient(Exception error) => error switch
    {
        HttpRequestException http => (int?)http.StatusCode is null or 408 or 429 or >= 500,
        IOException or OperationCanceledException => true,
        _ => false
    };

    private async Task<bool> DeliverAsync(Entry entry)
    {
        for (int attempt = 1; attempt <= 32 && !_stop.IsCancellationRequested; ++attempt)
        {
            long age = _clock() - entry.Started;
            if (age >= 45000) return false;
            var delivery = new Delivery(entry.At, attempt, attempt > 1 || age >= 1000);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter((int)Math.Min(3000, 45000 - age));
            try
            {
                await entry.Send(delivery, timeout.Token).ConfigureAwait(false);
                return true;
            }
            catch (Exception e)
            {
                if (!Transient(e) || attempt == 32) return false;
            }
            int delay = Math.Min(2000, 200 << Math.Min(4, attempt - 1));
            await _backoff(delay, _stop.Token).ConfigureAwait(false);
        }
        return false;
    }

    private async Task DrainAsync()
    {
        try
        {
            await foreach (var entry in _queue.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
                if (!await DeliverAsync(entry).ConfigureAwait(false)) entry.Failed();
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    internal async Task FinishAsync()
    {
        _queue.Writer.TryComplete();
        _stop.CancelAfter(5000);
        try { await _worker.WaitAsync(_stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        if (_worker.IsCompleted) _stop.Dispose();
    }
}

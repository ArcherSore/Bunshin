using System.Windows.Threading;

namespace Gui.Views;

// Decides whether a download has stayed below 1 MB/s for 5 seconds (MXU's slow-download rule). The engine reports the
// attempt's running average and sends nothing while the stream stalls, so rates come from byte deltas between
// samples on a monotonic clock, and a timer covers the time after the last sample.
internal sealed class SlowDownloadMonitor(TimeProvider clock, Action changed) : IDisposable
{
    private const double SlowBytesPerSecond = 1024 * 1024;
    private static readonly TimeSpan SlowDuration = TimeSpan.FromSeconds(5);

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private ITimer? _timer;
    private long? _lastTimestamp;
    private long _lastBytes;
    private long? _slowSince;

    internal bool IsSlow { get; private set; }

    internal void Sample(long bytes)
    {
        // Connection setup before the first byte does not count.
        if (bytes <= 0) {
            return;
        }
        var now = clock.GetTimestamp();
        if (_lastTimestamp is { } last && bytes >= _lastBytes) {
            var elapsed = clock.GetElapsedTime(last, now);
            if (elapsed <= TimeSpan.Zero) {
                return;
            }
            if ((bytes - _lastBytes) / elapsed.TotalSeconds >= SlowBytesPerSecond) {
                _slowSince = null;
            } else {
                _slowSince ??= last;
            }
        } else {
            _slowSince = null;
        }
        _lastTimestamp = now;
        _lastBytes = bytes;
        Evaluate();
    }

    internal void Reset()
    {
        _lastTimestamp = null;
        _slowSince = null;
        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        SetSlow(false);
    }

    public void Dispose() => _timer?.Dispose();

    private void Evaluate()
    {
        if (_lastTimestamp is not { } last) {
            SetSlow(false);
            return;
        }
        // Without a slow interval so far, a stall would begin at the last sample.
        var remaining = SlowDuration - clock.GetElapsedTime(_slowSince ?? last);
        if (remaining <= TimeSpan.Zero) {
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            SetSlow(true);
            return;
        }
        SetSlow(false);
        _timer ??= clock.CreateTimer(_ => _dispatcher.InvokeAsync(Evaluate), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _timer.Change(remaining, Timeout.InfiniteTimeSpan);
    }

    private void SetSlow(bool slow)
    {
        if (IsSlow != slow) {
            IsSlow = slow;
            changed();
        }
    }
}

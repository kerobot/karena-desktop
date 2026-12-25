namespace MouthSpike;

public sealed class SpeechActivityGuard : IDisposable
{
    private readonly object _sync = new();
    private readonly Action<string> _log;
    private readonly TimeProvider _timeProvider;
    private readonly ITimer _timer;
    private DateTimeOffset _expiresAt;
    private bool _active;
    private bool _disposed;

    public SpeechActivityGuard(Action<string>? log = null, TimeProvider? timeProvider = null)
    {
        _log = log ?? Console.WriteLine;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _timer = _timeProvider.CreateTimer(OnTimer, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public bool IsSpeaking
    {
        get
        {
            lock (_sync)
            {
                ExpireIfNeeded();
                return _active;
            }
        }
    }

    public DateTimeOffset ExpiresAt
    {
        get
        {
            lock (_sync)
            {
                return _expiresAt;
            }
        }
    }

    public void Extend(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "The guard duration must be positive.");
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var now = _timeProvider.GetUtcNow();
            ExpireIfNeeded(now);
            _expiresAt = (_active && _expiresAt > now ? _expiresAt : now) + duration;

            if (_active)
            {
                _log($"speech guard extended; expires at {_expiresAt:O}");
            }
            else
            {
                _active = true;
                _log($"speech guard entered; expires at {_expiresAt:O}");
            }

            _timer.Change(_expiresAt - now, Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer.Dispose();
            if (_active)
            {
                _active = false;
                _log("speech guard exited");
            }
        }
    }

    private void OnTimer(object? state)
    {
        lock (_sync)
        {
            if (_disposed || !_active)
            {
                return;
            }

            var now = _timeProvider.GetUtcNow();
            if (now < _expiresAt)
            {
                _timer.Change(_expiresAt - now, Timeout.InfiniteTimeSpan);
                return;
            }

            ExpireIfNeeded(now);
        }
    }

    private void ExpireIfNeeded() => ExpireIfNeeded(_timeProvider.GetUtcNow());

    private void ExpireIfNeeded(DateTimeOffset now)
    {
        if (_active && now >= _expiresAt)
        {
            _active = false;
            _log("speech guard exited");
        }
    }
}

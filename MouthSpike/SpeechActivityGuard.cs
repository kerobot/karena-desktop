namespace MouthSpike;

public sealed class SpeechActivityGuard : IDisposable
{
    private readonly object _sync = new();
    private readonly Action<string> _log;
    private readonly TimeProvider _timeProvider;
    private readonly ITimer _timer;
    private DateTimeOffset _expiresAt;
    private readonly List<GuardInterval> _intervals = [];
    private DateTimeOffset _historySince;
    private bool _active;
    private bool _playing;
    private float _playbackLevel;
    private TimeSpan _playbackTail;
    private bool _disposed;

    public SpeechActivityGuard(Action<string>? log = null, TimeProvider? timeProvider = null)
    {
        _log = log ?? Console.WriteLine;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _historySince = _timeProvider.GetUtcNow();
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
                UpdateCurrentInterval();
                _log($"speech guard extended; expires at {_expiresAt:O}");
            }
            else
            {
                _active = true;
                _intervals.Add(new GuardInterval(now, _expiresAt));
                _log($"speech guard entered; expires at {_expiresAt:O}");
            }

            _timer.Change(_expiresAt - now, Timeout.InfiniteTimeSpan);
        }
    }

    public void BeginPlayback(TimeSpan duration, TimeSpan tail)
    {
        if (tail < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(tail));
        lock (_sync)
        {
            if (_playing) throw new InvalidOperationException("Playback is already active.");
            Extend(duration + tail);
            _playing = true;
            _playbackLevel = 0;
            _playbackTail = tail;
        }
    }

    public void SetPlaybackLevel(float level)
    {
        lock (_sync)
        {
            _playbackLevel = _playing && float.IsFinite(level) ? Math.Clamp(level, 0, 1) : 0;
        }
    }

    public void EndPlayback()
    {
        lock (_sync)
        {
            if (!_playing) throw new InvalidOperationException("Playback is not active.");
            _playing = false;
            _playbackLevel = 0;
            EnsurePlaybackExpiry(_timeProvider.GetUtcNow());
        }
    }

    public GuardSnapshot Snapshot()
    {
        lock (_sync)
        {
            var now = _timeProvider.GetUtcNow();
            if (_playing) EnsurePlaybackExpiry(now);
            ExpireIfNeeded(now);
            while (_intervals.Count > 0 &&
                (_intervals.Count > 4096 || _intervals[0].End < now - TimeSpan.FromMinutes(2)))
            {
                _historySince = _intervals[0].End;
                _intervals.RemoveAt(0);
            }
            return new GuardSnapshot(_active, _expiresAt, _historySince, _intervals.ToArray(), _playing,
                _playing ? _playbackLevel : 0);
        }
    }

    private void EnsurePlaybackExpiry(DateTimeOffset now)
    {
        var minimum = now + _playbackTail;
        if (minimum > _expiresAt)
        {
            _expiresAt = minimum;
            UpdateCurrentInterval();
        }
        if (_active)
            _timer.Change(_expiresAt > now ? _expiresAt - now : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void UpdateCurrentInterval()
    {
        if (_intervals.Count > 0)
            _intervals[^1] = _intervals[^1] with { End = _expiresAt };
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
            if (_playing)
            {
                EnsurePlaybackExpiry(now);
                if (_expiresAt <= now)
                    _timer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
                return;
            }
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
        if (_playing)
        {
            EnsurePlaybackExpiry(now);
            return;
        }

        if (_active && now >= _expiresAt)
        {
            _active = false;
            _log("speech guard exited");
        }
    }
}

public sealed record GuardInterval(DateTimeOffset Start, DateTimeOffset End);
public sealed record GuardSnapshot(bool IsSpeaking, DateTimeOffset ExpiresAt,
    DateTimeOffset HistorySince, GuardInterval[] Intervals, bool IsPlaybackActive = false, float PlaybackLevel = 0);

using System.Globalization;

namespace IntegrationConsole;

public sealed class ConversationMode : IDisposable
{
    private readonly object _sync = new();
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly Action<string> _log;
    private readonly TimeSpan _duration;
    private long? _startedAt;

    public ConversationMode(TimeSpan duration, Action<string> log, TimeProvider? clock = null)
    {
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromHours(24))
            throw new ArgumentOutOfRangeException(nameof(duration));
        _duration = duration;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _clock = clock ?? TimeProvider.System;
        _timer = _clock.CreateTimer(OnTimer, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public static TimeSpan DurationFromEnvironment(Func<string, string?> get)
    {
        var value = get("CONVERSATION_TIMEOUT_SECONDS");
        if (value is null) return TimeSpan.FromSeconds(30);
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            seconds is < 1 or > 86400)
            throw new ArgumentException("CONVERSATION_TIMEOUT_SECONDS must be an integer between 1 and 86400.");
        return TimeSpan.FromSeconds(seconds);
    }

    public bool ShouldRespond(bool wakeWord)
    {
        lock (_sync)
        {
            ExpireIfNeeded();
            if (wakeWord && _startedAt is null)
            {
                _startedAt = _clock.GetTimestamp();
                _log($"conversation started; remaining {_duration.TotalSeconds:F1} s");
                _timer.Change(_duration, Timeout.InfiniteTimeSpan);
            }
            if (_startedAt is null) return false;
            _log($"conversation remaining {Remaining().TotalSeconds:F1} s");
            return true;
        }
    }

    public void ResponseCompleted()
    {
        lock (_sync)
        {
            ExpireIfNeeded();
            if (_startedAt is null)
                _log($"conversation started; remaining {_duration.TotalSeconds:F1} s");
            _startedAt = _clock.GetTimestamp();
            _timer.Change(_duration, Timeout.InfiniteTimeSpan);
            _log($"conversation remaining {_duration.TotalSeconds:F1} s (reset)");
        }
    }

    public void Dispose() => _timer.Dispose();

    private TimeSpan Remaining() => _duration - _clock.GetElapsedTime(_startedAt!.Value);

    private void ExpireIfNeeded()
    {
        if (_startedAt is not null && Remaining() <= TimeSpan.Zero)
        {
            _startedAt = null;
            _log("conversation ended; remaining 0.0 s");
        }
    }

    private void OnTimer(object? state)
    {
        lock (_sync)
        {
            ExpireIfNeeded();
            if (_startedAt is not null)
                _timer.Change(Remaining(), Timeout.InfiniteTimeSpan);
        }
    }
}

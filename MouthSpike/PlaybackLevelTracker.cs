namespace MouthSpike;

public sealed class PlaybackLevelTracker
{
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromMilliseconds(100);
    private readonly object _sync = new();
    private readonly TimeSpan _window;
    private readonly Queue<(DateTimeOffset Timestamp, float Level)> _peaks = new();

    public PlaybackLevelTracker(TimeSpan? window = null)
    {
        _window = window ?? DefaultWindow;
        if (_window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(window));
    }

    public void AddSamples(ReadOnlySpan<float> samples, DateTimeOffset timestamp)
    {
        var peak = 0f;
        foreach (var sample in samples)
        {
            if (float.IsFinite(sample))
                peak = Math.Max(peak, Math.Abs(sample));
        }

        lock (_sync)
        {
            _peaks.Enqueue((timestamp, Math.Min(peak, 1f)));
            Trim(timestamp);
        }
    }

    public float GetLevel(DateTimeOffset timestamp)
    {
        lock (_sync)
        {
            Trim(timestamp);
            return _peaks.Count == 0 ? 0 : _peaks.Max(item => item.Level);
        }
    }

    private void Trim(DateTimeOffset timestamp)
    {
        var cutoff = timestamp - _window;
        while (_peaks.Count > 0 && _peaks.Peek().Timestamp < cutoff)
            _peaks.Dequeue();
    }
}

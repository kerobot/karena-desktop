using IntegrationConsole;

namespace IntegrationConsole.Tests;

public sealed class ConversationModeTests
{
    [Fact]
    public void WakeStartsMode_ResponseRefreshesAndTimerEndsIt()
    {
        var clock = new ManualClock();
        var logs = new List<string>();
        using var mode = new ConversationMode(TimeSpan.FromSeconds(30), logs.Add, clock);
        Assert.False(mode.ShouldRespond(false));
        Assert.True(mode.ShouldRespond(true));
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.True(mode.ShouldRespond(false));
        mode.ResponseCompleted();
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.True(mode.ShouldRespond(false));
        clock.Advance(TimeSpan.FromSeconds(1));
        clock.FireTimer();
        Assert.False(mode.ShouldRespond(false));
        Assert.True(mode.ShouldRespond(true));
        Assert.Equal(2, logs.Count(message => message.Contains("conversation started")));
        Assert.Single(logs, message => message.Contains("conversation ended"));
        Assert.Contains(logs, message => message.Contains("remaining"));
    }

    [Fact]
    public void Duration_DefaultsToThirtySecondsAndValidatesInput()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), ConversationMode.DurationFromEnvironment(_ => null));
        Assert.Equal(TimeSpan.FromSeconds(45), ConversationMode.DurationFromEnvironment(_ => "45"));
        Assert.Throws<ArgumentException>(() => ConversationMode.DurationFromEnvironment(_ => "0"));
        Assert.Throws<ArgumentException>(() => ConversationMode.DurationFromEnvironment(_ => "invalid"));
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;
        private ManualTimer? _timer;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan value) => _timestamp += value.Ticks;
        public void FireTimer() => _timer!.Fire();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _timer = new ManualTimer(callback, state);
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Fire() => callback(state);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

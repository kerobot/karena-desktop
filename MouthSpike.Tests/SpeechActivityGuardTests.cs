using MouthSpike;
using Xunit;

namespace MouthSpike.Tests;

public sealed class SpeechActivityGuardTests
{
    [Fact]
    public void PlaybackGuard_CoversOverrunAndTailFromActualCompletion()
    {
        var clock = new ManualClock();
        using var guard = new SpeechActivityGuard(_ => { }, clock);
        guard.BeginPlayback(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1.5));
        var start = clock.GetUtcNow();

        clock.Advance(TimeSpan.FromSeconds(10));
        var during = guard.Snapshot();
        Assert.True(during.IsSpeaking);
        Assert.True(during.IsPlaybackActive);
        Assert.True(during.ExpiresAt >= clock.GetUtcNow().AddSeconds(1.5));

        clock.Advance(TimeSpan.FromMilliseconds(100));
        guard.EndPlayback();
        var after = guard.Snapshot();
        Assert.True(after.IsSpeaking);
        Assert.False(after.IsPlaybackActive);
        Assert.True(after.ExpiresAt >= clock.GetUtcNow().AddSeconds(1.5));
        Assert.Equal(start, Assert.Single(after.Intervals).Start);

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(guard.Snapshot().IsSpeaking);
    }

    [Fact]
    public void PlaybackGuard_ContinuesAcrossConsecutivePlayback()
    {
        var clock = new ManualClock();
        using var guard = new SpeechActivityGuard(_ => { }, clock);
        guard.BeginPlayback(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5));
        guard.EndPlayback();
        var firstExpiry = guard.ExpiresAt;
        guard.BeginPlayback(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5));
        Assert.True(guard.ExpiresAt >= firstExpiry.AddSeconds(2.5));
        Assert.Single(guard.Snapshot().Intervals);
        guard.EndPlayback();
    }

    [Fact]
    public async Task Extend_AddsToExistingExpiry_AndLogsEntryAndExit()
    {
        var logs = new List<string>();
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var guard = new SpeechActivityGuard(message =>
        {
            lock (logs)
            {
                logs.Add(message);
            }

            if (message == "speech guard exited")
            {
                exited.TrySetResult();
            }
        });

        guard.Extend(TimeSpan.FromMilliseconds(500));
        var firstExpiry = guard.ExpiresAt;
        guard.Extend(TimeSpan.FromMilliseconds(300));

        Assert.Equal(firstExpiry.AddMilliseconds(300), guard.ExpiresAt);
        Assert.True(guard.IsSpeaking);
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(guard.IsSpeaking);
        Assert.Contains(logs, message => message.StartsWith("speech guard entered", StringComparison.Ordinal));
        Assert.Contains(logs, message => message.StartsWith("speech guard extended", StringComparison.Ordinal));
        Assert.Contains("speech guard exited", logs);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}

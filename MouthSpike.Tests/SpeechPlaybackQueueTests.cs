using MouthSpike;
using Xunit;

namespace MouthSpike.Tests;

public sealed class SpeechPlaybackQueueTests
{
    [Fact]
    public async Task PlaybackOverrun_RemainsGuardedUntilAfterActualCompletion()
    {
        var clock = new ManualClock();
        using var guard = new SpeechActivityGuard(_ => { }, clock);
        var player = new BlockingAudioPlayer();
        await using var queue = new SpeechPlaybackQueue(
            new FakeTtsClient(), player, guard, TimeSpan.FromSeconds(1.5));

        var speech = queue.EnqueueAsync("first");
        await player.FirstPlayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True(guard.IsSpeaking);
        player.ReleaseFirstPlay.TrySetResult();
        await speech.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(guard.ExpiresAt >= clock.GetUtcNow().AddSeconds(1.5));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(guard.IsSpeaking);
    }

    [Fact]
    public async Task FailedPlayback_StillAppliesTail()
    {
        var clock = new ManualClock();
        using var guard = new SpeechActivityGuard(_ => { }, clock);
        await using var queue = new SpeechPlaybackQueue(
            new FakeTtsClient(), new FailingAudioPlayer(), guard, TimeSpan.FromSeconds(1.5));

        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync("first"));

        Assert.True(guard.IsSpeaking);
        Assert.True(guard.ExpiresAt >= clock.GetUtcNow().AddSeconds(1.5));
    }

    [Fact]
    public async Task EnqueueAsync_PlaysEverySpeechInOrderWithoutOverlapping()
    {
        var tts = new FakeTtsClient();
        var player = new BlockingAudioPlayer();
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = new SpeechPlaybackQueue(tts, player, guard);

        var first = queue.EnqueueAsync("first");
        await player.FirstPlayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = queue.EnqueueAsync("second");

        Assert.Equal(["first"], tts.Synthesized);
        Assert.Equal(1, player.PlayCount);

        player.ReleaseFirstPlay.TrySetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["first", "second"], tts.Synthesized);
        Assert.Equal(2, player.PlayCount);
        Assert.Equal(1, player.MaximumConcurrentPlays);
    }

    private sealed class FakeTtsClient : ITextToSpeechClient
    {
        public List<string> Synthesized { get; } = [];

        public Task<byte[]> SynthesizeAsync(string text, CancellationToken cancellationToken = default)
        {
            Synthesized.Add(text);
            return Task.FromResult(new byte[] { 1, 2, 3 });
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }

    private sealed class FailingAudioPlayer : IAudioPlayer
    {
        public TimeSpan GetDuration(ReadOnlyMemory<byte> wavAudio) => TimeSpan.FromMilliseconds(100);
        public Task PlayAsync(ReadOnlyMemory<byte> wavAudio, CancellationToken cancellationToken = default) =>
            Task.FromException(new InvalidOperationException("Playback failed."));
    }

    private sealed class BlockingAudioPlayer : IAudioPlayer
    {
        private int _activePlays;

        public TaskCompletionSource FirstPlayStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseFirstPlay { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int PlayCount { get; private set; }

        public int MaximumConcurrentPlays { get; private set; }

        public TimeSpan GetDuration(ReadOnlyMemory<byte> wavAudio) => TimeSpan.FromMilliseconds(100);

        public async Task PlayAsync(ReadOnlyMemory<byte> wavAudio, CancellationToken cancellationToken = default)
        {
            var active = Interlocked.Increment(ref _activePlays);
            MaximumConcurrentPlays = Math.Max(MaximumConcurrentPlays, active);
            PlayCount++;
            if (PlayCount == 1)
            {
                FirstPlayStarted.TrySetResult();
                await ReleaseFirstPlay.Task.WaitAsync(cancellationToken);
            }

            Interlocked.Decrement(ref _activePlays);
        }
    }
}

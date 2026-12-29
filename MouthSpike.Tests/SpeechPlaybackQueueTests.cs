using MouthSpike;
using System.Threading.Channels;
using Xunit;

namespace MouthSpike.Tests;

public sealed class SpeechPlaybackQueueTests
{
    private const string ThreeChunks = "1111111111111111111。2222222222222222222！3333333333333333333？";

    [Fact]
    public async Task Streaming_PrefetchesOnlyNextChunkAndKeepsGuardAcrossSlowSynthesis()
    {
        var clock = new ManualClock();
        using var guard = new SpeechActivityGuard(_ => { }, clock);
        var tts = new ControlledTtsClient();
        var player = new BlockingAudioPlayer();
        var logs = new List<string>();
        await using var queue = new SpeechPlaybackQueue(tts, player, guard, TimeSpan.FromSeconds(1), logs.Add);

        var speech = queue.EnqueueAsync(ThreeChunks);
        await tts.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, tts.Count);
        Assert.Equal(1, player.PlayCount);
        var initialExpiry = guard.ExpiresAt;
        player.ReleaseFirstPlay.TrySetResult();
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True(guard.IsSpeaking);
        tts.ReleaseSecond.TrySetResult();
        await speech.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(3, tts.Count);
        Assert.Equal(3, player.PlayCount);
        Assert.Equal(1, player.MaximumConcurrentPlays);
        Assert.True(guard.ExpiresAt > initialExpiry);
        Assert.True(guard.ExpiresAt >= clock.GetUtcNow().AddSeconds(1));
        Assert.Contains(logs, line => line.Contains("chunks: 3"));
        Assert.Contains(logs, line => line.Contains("first playback started in"));
        Assert.Contains(logs, line => line.Contains("chunk 2; characters 20"));
    }

    [Fact]
    public async Task Streaming_FailedPrefetchStopsUtteranceAndRetainsTail()
    {
        var tts = new ControlledTtsClient(failSecond: true);
        var player = new BlockingAudioPlayer();
        using var guard = new SpeechActivityGuard(_ => { });
        var logs = new List<string>();
        await using var queue = new SpeechPlaybackQueue(tts, player, guard, log: logs.Add);
        var speech = queue.EnqueueAsync(ThreeChunks);
        await tts.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        tts.ReleaseSecond.TrySetResult();
        player.ReleaseFirstPlay.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => speech);
        Assert.Equal(2, tts.Count);
        Assert.Equal(1, player.PlayCount);
        Assert.True(guard.IsSpeaking);
        Assert.Contains(logs, line => line.Contains("speech failed (InvalidOperationException)"));
    }

    [Fact]
    public async Task StreamingDisabled_SynthesizesWholeTextOnce()
    {
        var tts = new FakeTtsClient();
        var player = new BlockingAudioPlayer();
        player.ReleaseFirstPlay.TrySetResult();
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = new SpeechPlaybackQueue(tts, player, guard, sentenceStreaming: false);
        await queue.EnqueueAsync(ThreeChunks);
        Assert.Equal([ThreeChunks], tts.Synthesized);
        Assert.Equal(1, player.PlayCount);
    }

    [Theory]
    [InlineData(true, "<soft><shy>2222222222222222222！", "<shy>短い")]
    [InlineData(false, "2222222222222222222！", "短い")]
    public async Task Carryover_AppliesOnlyToLaterChunksAndCanBeDisabled(
        bool enabled, string second, string third)
    {
        var tts = new FakeTtsClient();
        var player = new BlockingAudioPlayer();
        player.ReleaseFirstPlay.TrySetResult();
        using var guard = new SpeechActivityGuard(_ => { });
        var logs = new List<string>();
        await using var queue = new SpeechPlaybackQueue(tts, player, guard, log: logs.Add,
            tagCarryover: enabled);
        const string first = "<soft><shy>1111111111111111111。";
        await queue.EnqueueAsync(first + "2222222222222222222！短い");
        Assert.Equal(new[] { first, second, third }, tts.Synthesized);
        Assert.Contains(logs, line => line.Contains("synthesis input") && line.Contains("styleCaption"));

        await queue.EnqueueAsync("普段の会話です。");
        Assert.Equal("普段の会話です。", tts.Synthesized.Last());
    }

    [Fact]
    public async Task Carryover_PreservesDelimitersAndWhisperRanges()
    {
        var tts = new FakeTtsClient();
        var player = new BlockingAudioPlayer();
        player.ReleaseFirstPlay.TrySetResult();
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = new SpeechPlaybackQueue(tts, player, guard, log: _ => { });
        await queue.EnqueueAsync("<whisper>1111111111111111111。</whisper><breath>2222222222222222222！<shy>3333333333333333333？");

        Assert.Equal(new[]
        {
            "<whisper>1111111111111111111。",
            "<whisper></whisper><whisper><breath>2222222222222222222！</whisper>",
            "<shy>3333333333333333333？"
        }, tts.Synthesized);
    }

    [Fact]
    public async Task Carryover_LimitsTagsOnShortChunksWithoutDroppingTheLastStyle()
    {
        var tts = new FakeTtsClient();
        var player = new BlockingAudioPlayer();
        player.ReleaseFirstPlay.TrySetResult();
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = new SpeechPlaybackQueue(tts, player, guard, log: _ => { });
        await queue.EnqueueAsync("<bright><soft><flustered>1111111111111111111。短い");
        Assert.Equal("<flustered>短い", tts.Synthesized.Last());
    }

    [Fact]
    public async Task Carryover_ReusesObservedWhisperClosingTag()
    {
        var tts = new FakeTtsClient();
        var player = new BlockingAudioPlayer();
        player.ReleaseFirstPlay.TrySetResult();
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = new SpeechPlaybackQueue(tts, player, guard, log: _ => { });
        await queue.EnqueueAsync("<whisper>1111111111111111111</whisper>。2222222222222222222！短い");

        Assert.Equal(new[]
        {
            "<whisper>1111111111111111111</whisper>。",
            "<whisper>2222222222222222222！</whisper>",
            "<whisper>短い</whisper>"
        }, tts.Synthesized);
    }

    [Fact]
    public async Task Streaming_DoesNotSynthesizeTagOnlyTrailingChunk()
    {
        var tts = new FakeTtsClient();
        var player = new BlockingAudioPlayer();
        player.ReleaseFirstPlay.TrySetResult();
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = new SpeechPlaybackQueue(tts, player, guard, log: _ => { });
        var chunks = Stream("最初の文章は普通に話します。", "次の文章も通常どおり読み上げます！", "</whisper>");

        await queue.EnqueueStreamingAsync(chunks);

        Assert.Equal(new[]
        {
            "最初の文章は普通に話します。",
            "次の文章も通常どおり読み上げます！"
        }, tts.Synthesized);
    }

    private static async IAsyncEnumerable<string> Stream(params string[] chunks)
    {
        foreach (var chunk in chunks)
        {
            yield return chunk;
            await Task.Yield();
        }
    }

    [Fact]
    public async Task LiveStream_KeepsGuardWhileWaitingForLaterSentence()
    {
        var clock = new ManualClock();
        using var guard = new SpeechActivityGuard(_ => { }, clock);
        var player = new BlockingAudioPlayer();
        var sentences = Channel.CreateUnbounded<string>();
        await using var queue = new SpeechPlaybackQueue(new FakeTtsClient(), player, guard,
            guardTail: TimeSpan.FromSeconds(1));
        var speech = queue.EnqueueStreamingAsync(sentences.Reader.ReadAllAsync());
        try
        {
            sentences.Writer.TryWrite("first");
            await player.FirstPlayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            player.ReleaseFirstPlay.TrySetResult();
            clock.Advance(TimeSpan.FromSeconds(10));

            Assert.False(speech.IsCompleted);
            Assert.True(guard.IsSpeaking);
            Assert.Single(guard.Snapshot().Intervals);

            sentences.Writer.TryWrite("second");
            sentences.Writer.TryComplete();
            await speech.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, player.PlayCount);
            Assert.Single(guard.Snapshot().Intervals);
            Assert.True(guard.ExpiresAt >= clock.GetUtcNow().AddSeconds(1));
        }
        finally
        {
            player.ReleaseFirstPlay.TrySetResult();
            sentences.Writer.TryComplete();
        }
    }

    [Fact]
    public async Task LiveStream_PlaybackFailureCancelsPendingSentenceRead()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        var sentences = Channel.CreateUnbounded<string>();
        await using var queue = new SpeechPlaybackQueue(new FakeTtsClient(), new FailingAudioPlayer(), guard);
        sentences.Writer.TryWrite("first");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                queue.EnqueueStreamingAsync(sentences.Reader.ReadAllAsync()).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(guard.IsSpeaking);
        }
        finally
        {
            sentences.Writer.TryComplete();
        }
    }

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
    public async Task Timings_UsePlayerStartNotificationAfterDeviceSetup()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        var player = new DelayedStartPlayer();
        await using var queue = new SpeechPlaybackQueue(new FakeTtsClient(), player, guard);
        var speech = queue.EnqueueWithTimingsAsync("first");
        try
        {
            await player.SetupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(speech.IsCompleted);
            player.ReleaseSetup.TrySetResult();
            var timings = await speech.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(player.StartedAt, timings.FirstPlaybackStartedAt);
        }
        finally
        {
            player.ReleaseSetup.TrySetResult();
        }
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

    private sealed class ControlledTtsClient(bool failSecond = false) : ITextToSpeechClient
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecond { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<byte[]> SynthesizeAsync(string text, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _count) == 2)
            {
                SecondStarted.TrySetResult();
                await ReleaseSecond.Task.WaitAsync(cancellationToken);
                if (failSecond) throw new InvalidOperationException("Synthesis failed.");
            }
            return [1, 2, 3];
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

    private sealed class DelayedStartPlayer : IAudioPlayer
    {
        public TaskCompletionSource SetupStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSetup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTimeOffset StartedAt { get; private set; }
        public TimeSpan GetDuration(ReadOnlyMemory<byte> audio) => TimeSpan.FromMilliseconds(100);
        public Task PlayAsync(ReadOnlyMemory<byte> audio, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The queue must request a playback-start notification.");

        public async Task PlayAsync(ReadOnlyMemory<byte> audio, Action<DateTimeOffset> onStarted,
            CancellationToken cancellationToken = default)
        {
            SetupStarted.TrySetResult();
            await ReleaseSetup.Task.WaitAsync(cancellationToken);
            StartedAt = DateTimeOffset.UtcNow;
            onStarted(StartedAt);
        }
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

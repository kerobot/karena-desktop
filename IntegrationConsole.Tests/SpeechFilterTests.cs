using IntegrationConsole;
using MouthSpike;

namespace IntegrationConsole.Tests;

public sealed class SpeechFilterTests
{
    [Theory]
    [InlineData(7999, true)]
    [InlineData(8000, false)]
    [InlineData(9000, false)]
    public void MinimumDuration_UsesSpeechSamples(int samples, bool rejected) =>
        Assert.Equal(rejected, SpeechFilter.IsTooShort(samples, 500));

    [Theory]
    [InlineData(0.59f, false)]
    [InlineData(0.6f, true)]
    [InlineData(0.99f, true)]
    [InlineData(float.NaN, true)]
    public void NoSpeech_RejectsProbabilityAtOrAboveThreshold(float probability, bool rejected) =>
        Assert.Equal(rejected, SpeechFilter.IsNoSpeech(probability, 0.6f));

    [Fact]
    public void GuardOverlap_RejectsSegmentsBeginningBeforeDuringAndEndingAfterGuard()
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = new GuardSnapshot(false, now.AddSeconds(3), now.AddSeconds(-10),
            [new GuardInterval(now, now.AddSeconds(3))]);

        Assert.False(SpeechFilter.OverlapsGuard(now.AddSeconds(-2), now.AddSeconds(-1), snapshot));
        Assert.True(SpeechFilter.OverlapsGuard(now.AddSeconds(-1), now.AddSeconds(1), snapshot));
        Assert.True(SpeechFilter.OverlapsGuard(now.AddSeconds(1), now.AddSeconds(2), snapshot));
        Assert.True(SpeechFilter.OverlapsGuard(now.AddSeconds(2), now.AddSeconds(4), snapshot));
        Assert.True(SpeechFilter.OverlapsGuard(now.AddSeconds(-1), now.AddSeconds(4), snapshot));
        Assert.False(SpeechFilter.OverlapsGuard(now.AddSeconds(4), now.AddSeconds(5), snapshot));
        Assert.True(SpeechFilter.OverlapsGuard(now.AddSeconds(-11), now.AddSeconds(-10), snapshot));
    }

    [Fact]
    public void Duration_ExcludesLeadingAndTrailingPadding()
    {
        var segmenter = new StreamingSpeechSegmenter(3, 1);
        segmenter.AddFrame(new float[512], 0);
        segmenter.AddFrame(new float[512], 1);
        segmenter.AddFrame(new float[512], 1);
        segmenter.AddFrame(new float[512], 0);
        segmenter.AddFrame(new float[512], 0);
        var audio = segmenter.AddFrame(new float[512], 0);

        Assert.NotNull(audio);
        Assert.Equal(1024, segmenter.LastSpeechSamples);
        Assert.Equal(2048, audio!.Length);
    }

    [Fact]
    public void Duration_DoesNotCountInternalSilence()
    {
        var segmenter = new StreamingSpeechSegmenter(3, 0);
        segmenter.AddFrame(new float[512], 1);
        segmenter.AddFrame(new float[512], 0);
        segmenter.AddFrame(new float[512], 1);
        segmenter.AddFrame(new float[512], 0);
        segmenter.AddFrame(new float[512], 0);
        segmenter.AddFrame(new float[512], 0);
        Assert.Equal(1024, segmenter.LastSpeechSamples);
    }

    [Fact]
    public void Disconnect_RequiresBothConservativeWaitAndLastGuardExpiry()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.False(SpeechFilter.CanContinueAfterDisconnect(now.AddSeconds(60), now, now));
        Assert.False(SpeechFilter.CanContinueAfterDisconnect(now.AddSeconds(61), now, now.AddSeconds(62)));
        Assert.True(SpeechFilter.CanContinueAfterDisconnect(now.AddSeconds(63), now, now.AddSeconds(62)));
    }

    [Fact]
    public async Task Overflow_DiscardPendingRemovesAllQueuedOldFrames()
    {
        var buffer = new AudioFrameBuffer(2);
        var now = DateTimeOffset.UtcNow;
        var frame = new AudioFrame([0], now, now);
        Assert.True(buffer.TryWrite(frame));
        Assert.True(buffer.TryWrite(frame));
        Assert.False(buffer.TryWrite(frame));
        Assert.True(buffer.ConsumeOverflow());
        Assert.Equal(2, buffer.DiscardPending());
        Assert.False(buffer.ConsumeOverflow());
        Assert.True(buffer.TryWrite(frame));
        buffer.Complete();
        var retained = new List<AudioFrame>();
        await foreach (var next in buffer.ReadAllAsync(CancellationToken.None)) retained.Add(next);
        Assert.Single(retained);
    }

    [Fact]
    public void Options_DefaultAndValidateEnvironment()
    {
        var defaults = SpeechFilterOptions.FromEnvironment(_ => null);
        Assert.Equal(500, defaults.MinimumSpeechMs);
        Assert.Equal(0.6f, defaults.NoSpeechThreshold);
        var options = SpeechFilterOptions.FromEnvironment(name => name switch
        {
            "EAR_MIN_SPEECH_MS" => "700",
            "EAR_NO_SPEECH_THRESHOLD" => "0.8",
            _ => null
        });
        Assert.Equal(new SpeechFilterOptions(700, 0.8f), options);
        Assert.Throws<ArgumentException>(() => SpeechFilterOptions.FromEnvironment(_ => "NaN"));
    }
}

using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Bridge;
using IntegrationConsole;
using MouthSpike;

namespace IntegrationConsole.Tests;

public sealed class StreamingPlaybackTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private const string First = "1111111111111111111。";
    private const string Second = "2222222222222222222！";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Streaming_PrefetchesBeforePreviousPlaybackCompletesAndKeepsOneGuard(bool failGeneration, bool tagged)
    {
        var directory = Path.Combine(Path.GetTempPath(), "karena-stream-test-" + Guid.NewGuid());
        PersonalityMemory? memory = null;
        if (tagged)
        {
            _ = PersonalityMemory.Load(directory);
            File.WriteAllText(Path.Combine(directory, "state.json"),
                """{"intimacy":25,"experienceStage":"familiar","likes":[],"dislikes":[],"shynessInterestBalance":50,"notes":""}""");
            memory = PersonalityMemory.Load(directory);
        }
        var first = tagged ? "<soft><flustered>" + First : First;
        var second = tagged ? "<soft><flustered>" + Second : Second;
        var style = memory?.StyleCaption ?? VoiceSettings.DefaultStyleCaption;
        using var timeout = new CancellationTokenSource(TestTimeout);
        var token = timeout.Token;
        var clock = new ManualClock();
        using var guard = new SpeechActivityGuard(_ => { }, clock);
        var tts = new ControlledTts();
        var player = new ControlledPlayer();
        await using var queue = new SpeechPlaybackQueue(tts, player, guard,
            guardTail: TimeSpan.FromSeconds(1), log: _ => { });
        await using var app = MouthApi.Create(queue, guard, "test-token");
        await app.StartAsync(token);
        using var mouth = new MouthClient("test-token", log: _ => { }, styleCaption: memory?.StyleCaption);
        using var brain = new StreamingBrain();
        using var generator = new LlamaResponseGenerator("brain-test", client: new HttpClient(brain),
            log: _ => { }, memory: memory);
        var incoming = new Utterance { Id = Guid.NewGuid(), Direction = "ear", Text = "カレナ" };
        var sentences = Channel.CreateUnbounded<string>();
        var generation = generator.GenerateStreamingAsync(incoming,
            (sentence, ct) => sentences.Writer.WriteAsync(sentence, ct).AsTask(), token);
        var playback = mouth.SpeakStreamingAsync(incoming.Id, sentences.Reader.ReadAllAsync(token), token);
        try
        {
            if (tagged)
                await brain.SendDeltaAsync("<so", token);
            await brain.SendDeltaAsync(tagged ? "ft><flustered><unknown>" + First : First, token);
            await player.FirstStarted.Task.WaitAsync(token);
            var firstExpiry = guard.ExpiresAt;
            Assert.False(generation.IsCompleted);

            await brain.SendDeltaAsync(Second, token);
            await tts.SecondStarted.Task.WaitAsync(token);
            Assert.False(player.ReleaseFirst.Task.IsCompleted);
            Assert.Equal(new[] { first, second }, tts.Texts);
            Assert.Equal(1, player.PlayCount);
            Assert.False(playback.IsCompleted);
            Assert.All(tts.Settings, settings => Assert.Equal(
                new VoiceSettings(VoiceSettings.DefaultVoiceCaption, style,
                    VoiceSettings.DefaultSeed), settings));

            if (failGeneration)
            {
                await brain.SendRawAsync("data: {invalid-json}\n\n", token);
                var error = await Assert.ThrowsAsync<StreamingGenerationException>(() => generation);
                Assert.Equal(first + Second, error.PartialText);
                await generator.GenerateAsync(new Utterance
                {
                    Id = Guid.NewGuid(), Direction = "ear", Text = "次の会話"
                }, token);
                using var history = JsonDocument.Parse(brain.LastBatchRequest!);
                Assert.Equal(first + Second,
                    history.RootElement.GetProperty("messages")[2].GetProperty("content").GetString());
            }
            else
            {
                await brain.SendRawAsync("data: [DONE]\n\n", token);
                await brain.CompleteAsync();
                Assert.Equal(first + Second, (await generation).Response.Text);
            }
            sentences.Writer.TryComplete();

            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.True(guard.IsSpeaking);
            player.ReleaseFirst.TrySetResult();
            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.True(guard.IsSpeaking);
            Assert.Single(guard.Snapshot().Intervals);
            tts.ReleaseSecond.TrySetResult();
            await player.SecondStarted.Task.WaitAsync(token);
            Assert.True(guard.IsSpeaking);
            Assert.True(guard.ExpiresAt > firstExpiry);
            Assert.Single(guard.Snapshot().Intervals);
            var beforeFinalCompletion = DateTimeOffset.UtcNow;
            player.ReleaseSecond.TrySetResult();

            var result = await playback.WaitAsync(token);
            Assert.Equal(incoming.Id, result.Id);
            Assert.Equal(new byte[] { 1, 2 }, player.Played);
            Assert.Equal(1, player.MaximumConcurrentPlays);
            Assert.Equal(VoiceSettings.DefaultSeed, result.Seed);
            Assert.True(result.FirstPlaybackStartedAt <= player.FirstStartedAt);
            Assert.True(result.FirstPlaybackStartedAt < beforeFinalCompletion);
            Assert.InRange((player.FirstStartedAt - result.FirstPlaybackStartedAt!.Value).TotalMilliseconds, 0, 100);
            Assert.True(guard.ExpiresAt >= clock.GetUtcNow().AddSeconds(1));
            clock.Advance(TimeSpan.FromSeconds(2));
            Assert.False(guard.IsSpeaking);
        }
        finally
        {
            sentences.Writer.TryComplete();
            player.ReleaseFirst.TrySetResult();
            player.ReleaseSecond.TrySetResult();
            tts.ReleaseSecond.TrySetResult();
            await brain.CompleteAsync();
            timeout.Cancel();
            try { await generation; }
            catch { }
            try { await playback; }
            catch { }
            await app.StopAsync(CancellationToken.None);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Streaming_UsesSceneStyleAtFirstPlayback()
    {
        var directory = Path.Combine(Path.GetTempPath(), "karena-memory-test-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        using var timeout = new CancellationTokenSource(TestTimeout);
        var token = timeout.Token;
        using var guard = new SpeechActivityGuard(_ => { });
        var tts = new ControlledTts();
        var player = new ControlledPlayer();
        await using var queue = new SpeechPlaybackQueue(tts, player, guard, log: _ => { });
        await using var app = MouthApi.Create(queue, guard, "test-token");
        try
        {
            File.WriteAllText(Path.Combine(directory, "state.json"),
                """{"intimacy":0,"experienceStage":"close"}""");
            var memory = PersonalityMemory.Load(directory);
            await app.StartAsync(token);
            using var mouth = new MouthClient("test-token", log: _ => { },
                styleCaptionProvider: () => memory.StyleCaption);
            using var brain = new StreamingBrain();
            using var generator = new LlamaResponseGenerator("brain-test", client: new HttpClient(brain),
                memory: memory, log: _ => { }, historyCompressionEnabled: false);
            var incoming = new Utterance { Id = Guid.NewGuid(), Direction = "ear", Text = "甘えたい" };
            var sentences = Channel.CreateUnbounded<string>();
            var generation = generator.GenerateStreamingAsync(incoming,
                (sentence, ct) => sentences.Writer.WriteAsync(sentence, ct).AsTask(), token);
            var playback = mouth.SpeakStreamingAsync(incoming.Id, sentences.Reader.ReadAllAsync(token), token);
            try
            {
                await brain.SendDeltaAsync("<breathy>" + First, token);
                await player.FirstStarted.Task.WaitAsync(token);
                Assert.Equal(memory.StyleCaption, Assert.Single(tts.Settings)!.StyleCaption);
                Assert.Equal("warm", memory.CurrentHumidityLevel);
                Assert.Equal(VoiceSettings.DefaultSeed, tts.Settings[0]!.Seed);
                Assert.False(generation.IsCompleted);
                await brain.SendRawAsync("data: [DONE]\n\n", token);
                await brain.CompleteAsync();
                await generation;
                sentences.Writer.TryComplete();
                player.ReleaseFirst.TrySetResult();
                await playback.WaitAsync(token);
            }
            finally
            {
                sentences.Writer.TryComplete();
                player.ReleaseFirst.TrySetResult();
                await brain.CompleteAsync();
                timeout.Cancel();
                try { await generation; } catch { }
                try { await playback; } catch { }
            }
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class StreamingBrain : HttpMessageHandler
    {
        private readonly Pipe _pipe = new();
        public string? LastBatchRequest { get; private set; }

        public Task SendDeltaAsync(string text, CancellationToken token) =>
            SendRawAsync("data: " + JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = text } } }
            }) + "\n\n", token);

        public async Task SendRawAsync(string text, CancellationToken token) =>
            await _pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(text), token);

        public ValueTask CompleteAsync() => _pipe.Writer.CompleteAsync();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/input_tokens"))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { input_tokens = 20 }) };
            var body = await request.Content!.ReadAsStringAsync(token);
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.GetProperty("stream").GetBoolean())
                return new(HttpStatusCode.OK) { Content = new StreamContent(_pipe.Reader.AsStream()) };
            LastBatchRequest = body;
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"元気！"}}]}""")
            };
        }
    }

    private sealed class ControlledTts : ITextToSpeechClient
    {
        public List<string> Texts { get; } = [];
        public List<VoiceSettings?> Settings { get; } = [];
        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecond { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<byte[]> SynthesizeAsync(string text, CancellationToken cancellationToken = default) =>
            SynthesizeAsync(text, null, cancellationToken);

        public async Task<byte[]> SynthesizeAsync(string text, VoiceSettings? settings,
            CancellationToken cancellationToken = default)
        {
            Texts.Add(text);
            Settings.Add(settings);
            if (Texts.Count == 2)
            {
                SecondStarted.TrySetResult();
                await ReleaseSecond.Task.WaitAsync(cancellationToken);
            }
            return [(byte)Texts.Count];
        }
    }

    private sealed class ControlledPlayer : IAudioPlayer
    {
        private int _active;
        public int PlayCount => Played.Count;
        public int MaximumConcurrentPlays { get; private set; }
        public List<byte> Played { get; } = [];
        public DateTimeOffset FirstStartedAt { get; private set; }
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecond { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan GetDuration(ReadOnlyMemory<byte> audio) => TimeSpan.FromMilliseconds(100);

        public async Task PlayAsync(ReadOnlyMemory<byte> audio, CancellationToken cancellationToken = default)
        {
            MaximumConcurrentPlays = Math.Max(MaximumConcurrentPlays, Interlocked.Increment(ref _active));
            Played.Add(audio.Span[0]);
            if (PlayCount == 1)
            {
                FirstStartedAt = DateTimeOffset.UtcNow;
                FirstStarted.TrySetResult();
                await ReleaseFirst.Task.WaitAsync(cancellationToken);
            }
            else
            {
                SecondStarted.TrySetResult();
                await ReleaseSecond.Task.WaitAsync(cancellationToken);
            }
            Interlocked.Decrement(ref _active);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UtcNow.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
    }
}

using System.Net;
using System.Text.Json;
using MouthSpike;
using Xunit;

namespace MouthSpike.Tests;

public sealed class IrodoriTtsClientTests
{
    [Theory]
    [InlineData(IrodoriTtsApiMode.Native, false)]
    [InlineData(IrodoriTtsApiMode.Native, true)]
    [InlineData(IrodoriTtsApiMode.OpenAiCompatible, false)]
    [InlineData(IrodoriTtsApiMode.OpenAiCompatible, true)]
    public async Task Streaming_UsesSameVoiceConditionsForEveryChunk(IrodoriTtsApiMode mode, bool random)
    {
        var path = Path.GetTempFileName();
        try
        {
            using var handler = new RecordingHandler();
            using var http = new HttpClient(handler);
            var client = new IrodoriTtsClient(http, new Uri("http://127.0.0.1:9880"),
                "test-token", "irodori-tts", "karena", referenceAudio: path, apiMode: mode);
            using var guard = new SpeechActivityGuard(_ => { });
            await using var queue = new SpeechPlaybackQueue(client, new ImmediatePlayer(), guard, log: _ => { });
            var result = await queue.EnqueueWithTimingsAsync(
                "1111111111111111111。2222222222222222222！",
                voiceSettings: new VoiceSettings(RandomSeed: random));

            Assert.Equal(2, handler.Bodies.Count);
            using var first = JsonDocument.Parse(handler.Bodies[0]);
            using var second = JsonDocument.Parse(handler.Bodies[1]);
            var a = first.RootElement;
            var b = second.RootElement;
            var aSettings = mode == IrodoriTtsApiMode.Native ? a : a.GetProperty("irodori");
            var bSettings = mode == IrodoriTtsApiMode.Native ? b : b.GetProperty("irodori");
            Assert.Equal(aSettings.GetProperty("seed").GetUInt64(), bSettings.GetProperty("seed").GetUInt64());
            Assert.Equal(result.Seed, aSettings.GetProperty("seed").GetUInt64());
            if (!random) Assert.Equal(VoiceSettings.DefaultSeed, result.Seed);
            Assert.Equal(VoiceSettings.DefaultStyleCaption, aSettings.GetProperty("style_caption").GetString());
            Assert.Equal(aSettings.GetProperty("style_caption").GetString(), bSettings.GetProperty("style_caption").GetString());
            if (mode == IrodoriTtsApiMode.Native)
            {
                Assert.Equal(!random, a.TryGetProperty("reference_audio", out _));
                Assert.Equal(!random, b.TryGetProperty("reference_audio", out _));
                Assert.Equal(random, a.TryGetProperty("voice_caption", out _));
                Assert.Equal(random, b.TryGetProperty("voice_caption", out _));
            }
            else
            {
                Assert.Equal("karena", a.GetProperty("voice").GetString());
                Assert.Equal("karena", b.GetProperty("voice").GetString());
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task SynthesizeAsync_FixedModeUsesReferenceWithoutVoiceCaption()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var handler = new RecordingHandler();
            using var http = new HttpClient(handler);
            var logs = new List<string>();
            var client = new IrodoriTtsClient(http, new Uri("http://127.0.0.1:9880"),
                "test-token", null, log: logs.Add, referenceAudio: path);

            var result = await client.SynthesizeWithVoiceAsync("別の文章", new VoiceSettings(Seed: 42));

            using var request = JsonDocument.Parse(handler.Body!);
            Assert.Equal(path, request.RootElement.GetProperty("reference_audio").GetString());
            Assert.False(request.RootElement.TryGetProperty("voice_caption", out _));
            Assert.Equal(VoiceSettings.DefaultStyleCaption, request.RootElement.GetProperty("style_caption").GetString());
            Assert.Equal(42UL, request.RootElement.GetProperty("seed").GetUInt64());
            Assert.Equal("", result.VoiceSettings.VoiceCaption);
            using var logged = JsonDocument.Parse(Assert.Single(logs)["synthesis voice ".Length..]);
            Assert.True(logged.RootElement.GetProperty("referenceAudio").GetBoolean());
            Assert.DoesNotContain(path, logs[0]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task SynthesizeAsync_RandomModeDoesNotUseReferenceEvenWhenMissing()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav");
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var client = new IrodoriTtsClient(http, new Uri("http://127.0.0.1:9880"),
            "test-token", null, referenceAudio: path);

        await client.SynthesizeWithVoiceAsync("声探し", new VoiceSettings(RandomSeed: true));

        using var request = JsonDocument.Parse(handler.Body!);
        Assert.False(request.RootElement.TryGetProperty("reference_audio", out _));
        Assert.Equal(VoiceSettings.DefaultVoiceCaption, request.RootElement.GetProperty("voice_caption").GetString());
    }

    [Fact]
    public async Task SynthesizeAsync_MissingReferenceFailsRatherThanFallingBack()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav");
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var client = new IrodoriTtsClient(http, new Uri("http://127.0.0.1:9880"),
            "test-token", null, referenceAudio: path);

        await Assert.ThrowsAsync<FileNotFoundException>(() => client.SynthesizeWithVoiceAsync("hello"));
        Assert.Null(handler.Body);
    }

    [Fact]
    public async Task SynthesizeAsync_OfficialApiUsesNamedVoiceWithoutSendingReferenceOrVoiceCaption()
    {
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var client = new IrodoriTtsClient(http, new Uri("http://127.0.0.1:9880"),
            "test-token", "irodori-tts", "karena", styleCaption: VoiceSettings.DefaultStyleCaption,
            apiMode: IrodoriTtsApiMode.OpenAiCompatible,
            referenceAudio: Path.Combine(Path.GetTempPath(), "reference.wav"));

        var result = await client.SynthesizeWithVoiceAsync("hello");

        Assert.Equal("/v1/audio/speech", handler.Path);
        Assert.Equal("Bearer", handler.AuthorizationScheme);
        Assert.Equal("test-token", handler.AuthorizationParameter);
        using var request = JsonDocument.Parse(handler.Body!);
        Assert.Equal("irodori-tts", request.RootElement.GetProperty("model").GetString());
        Assert.Equal("hello", request.RootElement.GetProperty("input").GetString());
        Assert.Equal("karena", request.RootElement.GetProperty("voice").GetString());
        Assert.Equal("wav", request.RootElement.GetProperty("response_format").GetString());
        Assert.False(request.RootElement.TryGetProperty("voice_caption", out _));
        Assert.False(request.RootElement.TryGetProperty("style_caption", out _));
        Assert.False(request.RootElement.TryGetProperty("seed", out _));
        Assert.False(request.RootElement.TryGetProperty("reference_audio", out _));
        var irodori = request.RootElement.GetProperty("irodori");
        Assert.Equal(VoiceSettings.DefaultStyleCaption, irodori.GetProperty("style_caption").GetString());
        Assert.Equal(VoiceSettings.DefaultSeed, irodori.GetProperty("seed").GetUInt64());
        Assert.Equal("", result.VoiceSettings.VoiceCaption);
    }

    [Fact]
    public async Task SynthesizeAsync_OfficialLogsEndpointVoiceAndExactPayloadSettings()
    {
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var logs = new List<string>();
        var client = new IrodoriTtsClient(http, new Uri("http://127.0.0.1:8088/"),
            "test-token", "irodori-tts", "karena", log: logs.Add,
            apiMode: IrodoriTtsApiMode.OpenAiCompatible);

        client.LogConfiguration();
        await client.SynthesizeAsync("hello", new VoiceSettings(StyleCaption: "明るく話す。", Seed: 42));

        using var configuration = JsonDocument.Parse(logs[0]["TTS configuration ".Length..]);
        Assert.Equal("official", configuration.RootElement.GetProperty("apiMode").GetString());
        Assert.Equal("http://127.0.0.1:8088/v1/audio/speech", configuration.RootElement.GetProperty("endpoint").GetString());
        Assert.Equal("karena", configuration.RootElement.GetProperty("voice").GetString());
        Assert.False(configuration.RootElement.GetProperty("voiceCaptionConfigured").GetBoolean());
        Assert.True(configuration.RootElement.GetProperty("styleCaptionIncluded").GetBoolean());

        using var request = JsonDocument.Parse(handler.Body!);
        using var synthesis = JsonDocument.Parse(logs[1]["synthesis voice ".Length..]);
        Assert.Equal("official", synthesis.RootElement.GetProperty("apiMode").GetString());
        Assert.Equal(handler.RequestUri, synthesis.RootElement.GetProperty("endpoint").GetString());
        Assert.Equal(request.RootElement.GetProperty("voice").GetString(), synthesis.RootElement.GetProperty("voice").GetString());
        Assert.Equal("fixed", synthesis.RootElement.GetProperty("seedMode").GetString());
        Assert.Null(synthesis.RootElement.GetProperty("voiceCaption").GetString());
        Assert.Equal("明るく話す。", synthesis.RootElement.GetProperty("styleCaption").GetString());
        Assert.Equal(42UL, synthesis.RootElement.GetProperty("seed").GetUInt64());
    }

    [Fact]
    public async Task SynthesizeAsync_OfficialRandomModeKeepsRandomSeedAndOmitsVoiceCaption()
    {
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var client = new IrodoriTtsClient(http, new Uri("http://127.0.0.1:8088/"),
            "test-token", "irodori-tts", "karena", apiMode: IrodoriTtsApiMode.OpenAiCompatible);

        var first = await client.SynthesizeWithVoiceAsync("first", new VoiceSettings(RandomSeed: true));
        var second = await client.SynthesizeWithVoiceAsync("second", new VoiceSettings(RandomSeed: true));

        Assert.NotEqual(first.VoiceSettings.Seed, second.VoiceSettings.Seed);
        using var request = JsonDocument.Parse(handler.Body!);
        Assert.False(request.RootElement.TryGetProperty("voice_caption", out _));
        Assert.Equal(second.VoiceSettings.Seed, request.RootElement.GetProperty("irodori").GetProperty("seed").GetUInt64());
    }

    [Fact]
    public async Task SynthesizeAsync_UsesBearerAuthenticationAndFixedVoiceDefaults()
    {
        using var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);
        var client = new IrodoriTtsClient(
            httpClient,
            new Uri("http://127.0.0.1:9880"),
            "test-token",
            null,
            "test-voice");

        var synthesis = await client.SynthesizeWithVoiceAsync("hello");

        Assert.Equal(new byte[] { 1, 2, 3 }, synthesis.Audio);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("/v1/irodori/synthesize", handler.Path);
        Assert.Equal("Bearer", handler.AuthorizationScheme);
        Assert.Equal("test-token", handler.AuthorizationParameter);
        using var request = JsonDocument.Parse(handler.Body!);
        Assert.Equal("hello", request.RootElement.GetProperty("text").GetString());
        Assert.Equal(VoiceSettings.DefaultVoiceCaption,
            request.RootElement.GetProperty("voice_caption").GetString());
        Assert.Equal(VoiceSettings.DefaultStyleCaption, request.RootElement.GetProperty("style_caption").GetString());
        Assert.Equal("wav", request.RootElement.GetProperty("response_format").GetString());
        Assert.False(request.RootElement.TryGetProperty("input", out _));
        Assert.False(request.RootElement.TryGetProperty("model", out _));
        Assert.False(request.RootElement.TryGetProperty("voice", out _));
        var wireSeed = request.RootElement.GetProperty("seed").GetUInt64();
        Assert.Equal(VoiceSettings.DefaultSeed, wireSeed);
        Assert.Equal(wireSeed, synthesis.VoiceSettings.Seed);
        Assert.Equal(VoiceSettings.DefaultVoiceCaption, synthesis.VoiceSettings.VoiceCaption);
        Assert.Equal(VoiceSettings.DefaultStyleCaption, synthesis.VoiceSettings.StyleCaption);
    }

    [Theory]
    [InlineData(null, "fixed")]
    [InlineData("random", "random")]
    public void LogConfiguration_ShowsActiveApiAndSeedMode(string? configuredSeed, string expectedMode)
    {
        using var httpClient = new HttpClient();
        var logs = new List<string>();
        ulong? seed = configuredSeed is null ? VoiceSettings.DefaultSeed : null;
        var client = new IrodoriTtsClient(httpClient, new Uri("http://127.0.0.1:9880"),
            "test-token", null, seed: seed, log: logs.Add);

        client.LogConfiguration();

        var line = Assert.Single(logs);
        Assert.All(line, character => Assert.InRange(character, '\0', '\x7f'));
        using var settings = JsonDocument.Parse(line["TTS configuration ".Length..]);
        Assert.Equal("rust", settings.RootElement.GetProperty("apiMode").GetString());
        Assert.Equal(expectedMode, settings.RootElement.GetProperty("seedMode").GetString());
        Assert.True(settings.RootElement.GetProperty("voiceCaptionConfigured").GetBoolean());
        Assert.True(settings.RootElement.GetProperty("styleCaptionIncluded").GetBoolean());
    }

    [Fact]
    public async Task SynthesizeAsync_RandomModeGeneratesANewSeedForEachSynthesis()
    {
        using var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);
        var client = new IrodoriTtsClient(httpClient, new Uri("http://127.0.0.1:9880"),
            "test-token", "test-model", seed: null);

        var first = await client.SynthesizeWithVoiceAsync("first", new VoiceSettings(RandomSeed: true));
        var second = await client.SynthesizeWithVoiceAsync("second", new VoiceSettings(RandomSeed: true));

        Assert.NotEqual(first.VoiceSettings.Seed, second.VoiceSettings.Seed);
    }

    [Fact]
    public async Task SynthesizeAsync_SendsCaptionsAndSeed()
    {
        using var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);
        var client = new IrodoriTtsClient(
            httpClient, new Uri("http://127.0.0.1:9880"), "test-token", "test-model",
            voiceCaption: "元気な女の子の声。", styleCaption: "明るく話す。", seed: 42);

        await client.SynthesizeAsync("hello");

        Assert.Equal("/v1/irodori/synthesize", handler.Path);
        Assert.Equal("Bearer", handler.AuthorizationScheme);
        using var request = JsonDocument.Parse(handler.Body!);
        Assert.Equal("元気な女の子の声。", request.RootElement.GetProperty("voice_caption").GetString());
        Assert.Equal("明るく話す。", request.RootElement.GetProperty("style_caption").GetString());
        Assert.Equal(42UL, request.RootElement.GetProperty("seed").GetUInt64());
    }

    [Fact]
    public async Task SynthesizeAsync_RustEndpointKeepsExistingRequestWhenDefaultModeIsUsed()
    {
        using var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);
        var client = new IrodoriTtsClient(
            httpClient, new Uri("http://127.0.0.1:9880"), "test-token", null, "test-voice");

        await client.SynthesizeAsync("hello");

        Assert.Equal("/v1/irodori/synthesize", handler.Path);
        using var request = JsonDocument.Parse(handler.Body!);
        Assert.Equal("hello", request.RootElement.GetProperty("text").GetString());
        Assert.Equal("wav", request.RootElement.GetProperty("response_format").GetString());
        Assert.Equal(VoiceSettings.DefaultSeed, request.RootElement.GetProperty("seed").GetUInt64());
        Assert.False(request.RootElement.TryGetProperty("input", out _));
        Assert.False(request.RootElement.TryGetProperty("irodori", out _));
    }

    [Fact]
    public async Task SynthesizeAsync_LogsAndSendsPerRequestOverrides()
    {
        using var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);
        var logs = new List<string>();
        var client = new IrodoriTtsClient(httpClient, new Uri("http://127.0.0.1:9880"),
            "test-token", "test-model", voiceCaption: "環境声", styleCaption: "環境話し方",
            seed: 2, log: logs.Add);

        await client.SynthesizeAsync("hello", new VoiceSettings("指定声😀", "指定話し方", 42));

        using var request = JsonDocument.Parse(handler.Body!);
        Assert.Equal("指定声😀", request.RootElement.GetProperty("voice_caption").GetString());
        Assert.Equal("指定話し方", request.RootElement.GetProperty("style_caption").GetString());
        Assert.Equal(42UL, request.RootElement.GetProperty("seed").GetUInt64());
        var line = Assert.Single(logs);
        Assert.All(line, character => Assert.InRange(character, '\0', '\x7f'));
        Assert.Contains(@"\u6307\u5B9A\u58F0\uD83D\uDE00", line);
        Assert.Contains(@"\u6307\u5B9A\u8A71\u3057\u65B9", line);
        using var logged = JsonDocument.Parse(line["synthesis voice ".Length..]);
        Assert.Equal("rust", logged.RootElement.GetProperty("apiMode").GetString());
        Assert.Equal("fixed", logged.RootElement.GetProperty("seedMode").GetString());
        Assert.Equal(request.RootElement.GetProperty("voice_caption").GetString(), logged.RootElement.GetProperty("voiceCaption").GetString());
        Assert.Equal(request.RootElement.GetProperty("style_caption").GetString(), logged.RootElement.GetProperty("styleCaption").GetString());
        Assert.Equal(42UL, logged.RootElement.GetProperty("seed").GetUInt64());
        Assert.DoesNotContain("test-token", line);
    }

    [Fact]
    public async Task SynthesizeAsync_RandomModeLogsExactSeedSentToServer()
    {
        using var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);
        var logs = new List<string>();
        var client = new IrodoriTtsClient(httpClient, new Uri("http://127.0.0.1:9880"),
            "test-token", "test-model", seed: null, log: logs.Add);

        await client.SynthesizeAsync("hello");

        using var request = JsonDocument.Parse(handler.Body!);
        using var logged = JsonDocument.Parse(Assert.Single(logs)["synthesis voice ".Length..]);
        Assert.Equal("random", logged.RootElement.GetProperty("seedMode").GetString());
        Assert.Equal(request.RootElement.GetProperty("seed").GetUInt64(), logged.RootElement.GetProperty("seed").GetUInt64());
    }

    [Fact]
    public async Task SynthesizeAsync_RandomRequestOverridesFixedSeed()
    {
        using var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);
        var logs = new List<string>();
        var client = new IrodoriTtsClient(httpClient, new Uri("http://127.0.0.1:9880"),
            "test-token", "test-model", seed: 42, log: logs.Add);

        var result = await client.SynthesizeWithVoiceAsync("hello", new VoiceSettings(RandomSeed: true));

        using var request = JsonDocument.Parse(handler.Body!);
        using var logged = JsonDocument.Parse(Assert.Single(logs)["synthesis voice ".Length..]);
        Assert.Equal(request.RootElement.GetProperty("seed").GetUInt64(), logged.RootElement.GetProperty("seed").GetUInt64());
        Assert.Equal(logged.RootElement.GetProperty("seed").GetUInt64(), result.VoiceSettings.Seed);
        Assert.Equal("hello", request.RootElement.GetProperty("text").GetString());
        Assert.Equal(VoiceSettings.DefaultVoiceCaption, result.VoiceSettings.VoiceCaption);
        Assert.Equal(VoiceSettings.DefaultStyleCaption, result.VoiceSettings.StyleCaption);
    }

    [Fact]
    public void Constructor_RejectsNonLoopbackEndpoint()
    {
        using var httpClient = new HttpClient();

        Assert.Throws<ArgumentException>(() => new IrodoriTtsClient(
            httpClient,
            new Uri("https://example.com"),
            "test-token",
            "test-model"));
    }

    [Fact]
    public void Constructor_RequiresModelForOpenAiCompatibleMode()
    {
        using var httpClient = new HttpClient();

        Assert.Throws<ArgumentNullException>(() => new IrodoriTtsClient(
            httpClient, new Uri("http://127.0.0.1:9880"), "test-token", null,
            apiMode: IrodoriTtsApiMode.OpenAiCompatible));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public HttpMethod? Method { get; private set; }

        public string? Path { get; private set; }

        public string? RequestUri { get; private set; }

        public string? AuthorizationScheme { get; private set; }

        public string? AuthorizationParameter { get; private set; }

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Method = request.Method;
            Path = request.RequestUri?.AbsolutePath;
            RequestUri = request.RequestUri?.AbsoluteUri;
            AuthorizationScheme = request.Headers.Authorization?.Scheme;
            AuthorizationParameter = request.Headers.Authorization?.Parameter;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Bodies.Add(Body);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3])
            };
        }

    }

    private sealed class ImmediatePlayer : IAudioPlayer
    {
        public TimeSpan GetDuration(ReadOnlyMemory<byte> wavAudio) => TimeSpan.FromMilliseconds(100);
        public Task PlayAsync(ReadOnlyMemory<byte> wavAudio, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}

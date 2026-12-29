using System.Text;
using System.Text.Json;
using System.Net;
using Microsoft.AspNetCore.Http;
using MouthSpike;
using Xunit;

namespace MouthSpike.Tests;

public sealed class MouthApiTests
{
    private const string Token = "test-only-api-token";

    [Fact]
    public async Task Speak_IntermediateSynthesisFailureReturnsServiceUnavailable()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = new SpeechPlaybackQueue(new FailingSecondTtsClient(), new FakeAudioPlayer(), guard);
        var service = new MouthApiService(queue, guard, Token);
        var context = NewContext(new SpeakRequest(Guid.NewGuid(), DateTimeOffset.UtcNow,
            "1111111111111111111。2222222222222222222！終わり。"));

        await service.HandleSpeakAsync(context);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.True(guard.IsSpeaking);
    }

    [Fact]
    public async Task Speak_FixedAndRandomRequestsSelectReferencePerUtterance()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var guard = new SpeechActivityGuard(_ => { });
            using var handler = new RecordingHandler();
            using var http = new HttpClient(handler);
            var tts = new IrodoriTtsClient(http, new Uri("http://127.0.0.1:9880"),
                "test-token", null, referenceAudio: path);
            await using var queue = new SpeechPlaybackQueue(tts, new FakeAudioPlayer(), guard);
            var service = new MouthApiService(queue, guard, Token);
            var fixedRequest = NewContext(new SpeakRequest(Guid.NewGuid(), DateTimeOffset.UtcNow, "こんにちは",
                VoiceSettings.DefaultVoiceCaption, VoiceSettings.DefaultStyleCaption, VoiceSettings.DefaultSeed));

            await service.HandleSpeakAsync(fixedRequest);

            Assert.Equal(StatusCodes.Status200OK, fixedRequest.Response.StatusCode);
            using (var payload = JsonDocument.Parse(handler.Body!))
            {
                Assert.Equal(path, payload.RootElement.GetProperty("reference_audio").GetString());
                Assert.False(payload.RootElement.TryGetProperty("voice_caption", out _));
            }
            fixedRequest.Response.Body.Position = 0;
            var response = await JsonSerializer.DeserializeAsync<SpeakResponse>(
                fixedRequest.Response.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Equal("", response!.VoiceCaption);

            var randomRequest = NewContext(new SpeakRequest(Guid.NewGuid(), DateTimeOffset.UtcNow, "またね",
                RandomSeed: true));
            await service.HandleSpeakAsync(randomRequest);

            Assert.Equal(StatusCodes.Status200OK, randomRequest.Response.StatusCode);
            using var randomPayload = JsonDocument.Parse(handler.Body!);
            Assert.False(randomPayload.RootElement.TryGetProperty("reference_audio", out _));
            Assert.Equal(VoiceSettings.DefaultVoiceCaption,
                randomPayload.RootElement.GetProperty("voice_caption").GetString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Speak_RequiresBearerToken()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = CreateQueue(guard);
        var service = new MouthApiService(queue, guard, Token);
        var context = NewContext(withToken: false);

        await service.HandleSpeakAsync(context);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task Speak_QueuesFreshUtteranceAndRejectsDuplicateId()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        var tts = new FakeTtsClient();
        await using var queue = new SpeechPlaybackQueue(tts, new FakeAudioPlayer(), guard);
        var service = new MouthApiService(queue, guard, Token);
        var request = new SpeakRequest(Guid.NewGuid(), DateTimeOffset.UtcNow, "こんにちは");
        var first = NewContext(request);

        await service.HandleSpeakAsync(first);

        Assert.Equal(StatusCodes.Status200OK, first.Response.StatusCode);
        first.Response.Body.Position = 0;
        var result = await JsonSerializer.DeserializeAsync<SpeakResponse>(
            first.Response.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(request.Id, result!.Id);
        Assert.Equal(tts.Settings!.Seed, result.Seed);
        Assert.Equal(VoiceSettings.DefaultVoiceCaption, result.VoiceCaption);
        Assert.Equal(VoiceSettings.DefaultStyleCaption, result.StyleCaption);
        Assert.True(guard.IsSpeaking);

        var duplicate = NewContext(request);
        await service.HandleSpeakAsync(duplicate);

        Assert.Equal(StatusCodes.Status409Conflict, duplicate.Response.StatusCode);
    }

    [Fact]
    public async Task Speak_RejectsUtteranceOutsideFreshnessWindow()
    {
        var now = DateTimeOffset.UtcNow;
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = CreateQueue(guard);
        var service = new MouthApiService(queue, guard, Token, new FixedTimeProvider(now));
        var stale = NewContext(new SpeakRequest(Guid.NewGuid(), now.AddSeconds(-61), "こんにちは"));

        await service.HandleSpeakAsync(stale);

        Assert.Equal(StatusCodes.Status400BadRequest, stale.Response.StatusCode);
    }

    [Fact]
    public async Task Speak_PassesVoiceOverridesThroughQueue()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        var tts = new FakeTtsClient();
        await using var queue = new SpeechPlaybackQueue(tts, new FakeAudioPlayer(), guard);
        var service = new MouthApiService(queue, guard, Token);
        var context = NewContext(new SpeakRequest(Guid.NewGuid(), DateTimeOffset.UtcNow, "こんにちは",
            "指定声", "指定口調", 60));

        await service.HandleSpeakAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(new VoiceSettings("指定声", "指定口調", 60), tts.Settings);
    }

    [Fact]
    public async Task Speak_SendsRequestOverridesAndConfiguredFallbacksToIrodori()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var logs = new List<string>();
        var tts = new IrodoriTtsClient(http, new Uri("http://127.0.0.1:9880"),
            "test-token", "test-model", voiceCaption: "環境声", styleCaption: "環境口調", seed: 10,
            log: logs.Add);
        await using var queue = new SpeechPlaybackQueue(tts, new FakeAudioPlayer(), guard);
        var service = new MouthApiService(queue, guard, Token);
        var context = NewContext(new SpeakRequest(Guid.NewGuid(), DateTimeOffset.UtcNow, "こんにちは",
            VoiceCaption: "指定声", Seed: 0));

        await service.HandleSpeakAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("/v1/irodori/synthesize", handler.Path);
        using var payload = JsonDocument.Parse(handler.Body!);
        Assert.Equal("こんにちは", payload.RootElement.GetProperty("text").GetString());
        Assert.Equal("wav", payload.RootElement.GetProperty("response_format").GetString());
        Assert.Equal("指定声", payload.RootElement.GetProperty("voice_caption").GetString());
        Assert.Equal("環境口調", payload.RootElement.GetProperty("style_caption").GetString());
        Assert.Equal(0UL, payload.RootElement.GetProperty("seed").GetUInt64());
        context.Response.Body.Position = 0;
        var responseJson = await new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEndAsync();
        var response = JsonSerializer.Deserialize<SpeakResponse>(
            responseJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("指定声", response!.VoiceCaption);
        Assert.Equal("環境口調", response.StyleCaption);
        Assert.Equal(0UL, response.Seed);
        using var logged = JsonDocument.Parse(Assert.Single(logs)["synthesis voice ".Length..]);
        Assert.Equal("rust", logged.RootElement.GetProperty("apiMode").GetString());
        Assert.Equal("fixed", logged.RootElement.GetProperty("seedMode").GetString());
        Assert.Equal(0UL, logged.RootElement.GetProperty("seed").GetUInt64());
    }

    [Fact]
    public async Task Speak_DefaultSettingsUseSameNativePayloadAsDirectClient()
    {
        const string text = "同じ文章です。";
        using var directHandler = new RecordingHandler();
        using var directHttp = new HttpClient(directHandler);
        var directClient = new IrodoriTtsClient(directHttp, new Uri("http://127.0.0.1:9880"),
            "test-token", null);
        await directClient.SynthesizeWithVoiceAsync(text);

        using var apiHandler = new RecordingHandler();
        using var apiHttp = new HttpClient(apiHandler);
        var apiClient = new IrodoriTtsClient(apiHttp, new Uri("http://127.0.0.1:9880"),
            "test-token", null);
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = new SpeechPlaybackQueue(apiClient, new FakeAudioPlayer(), guard);
        var service = new MouthApiService(queue, guard, Token);
        var context = NewContext(new SpeakRequest(Guid.NewGuid(), DateTimeOffset.UtcNow, text));

        await service.HandleSpeakAsync(context);

        Assert.Equal("/v1/irodori/synthesize", directHandler.Path);
        Assert.Equal(directHandler.Path, apiHandler.Path);
        Assert.Equal(directHandler.Body, apiHandler.Body);
    }

    [Fact]
    public async Task Speak_RandomSeedOverrideReportsTheSeedSentToIrodori()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var logs = new List<string>();
        var tts = new IrodoriTtsClient(http, new Uri("http://127.0.0.1:9880"),
            "test-token", null, log: logs.Add);
        await using var queue = new SpeechPlaybackQueue(tts, new FakeAudioPlayer(), guard);
        var service = new MouthApiService(queue, guard, Token);
        var context = NewContext(new SpeakRequest(Guid.NewGuid(), DateTimeOffset.UtcNow, "こんにちは",
            RandomSeed: true));

        await service.HandleSpeakAsync(context);

        context.Response.Body.Position = 0;
        var response = await JsonSerializer.DeserializeAsync<SpeakResponse>(
            context.Response.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var payload = JsonDocument.Parse(handler.Body!);
        Assert.Equal("/v1/irodori/synthesize", handler.Path);
        Assert.Equal("こんにちは", payload.RootElement.GetProperty("text").GetString());
        Assert.Equal(payload.RootElement.GetProperty("seed").GetUInt64(), response!.Seed);
        Assert.NotEqual(VoiceSettings.DefaultSeed, response.Seed);
        using var logged = JsonDocument.Parse(Assert.Single(logs)["synthesis voice ".Length..]);
        Assert.Equal("rust", logged.RootElement.GetProperty("apiMode").GetString());
        Assert.Equal("random", logged.RootElement.GetProperty("seedMode").GetString());
    }

    [Fact]
    public async Task Speak_RejectsConflictingRandomAndFixedSeed()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = CreateQueue(guard);
        var service = new MouthApiService(queue, guard, Token);
        var context = NewContext(new SpeakRequest(Guid.NewGuid(), DateTimeOffset.UtcNow, "こんにちは",
            Seed: 1, RandomSeed: true));

        await service.HandleSpeakAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    [Fact]
    public async Task Speak_PreservesPayloadTooLargeStatus()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = CreateQueue(guard);
        var service = new MouthApiService(queue, guard, Token);
        var oversized = NewContext();
        oversized.Request.ContentType = "application/json";
        oversized.Request.Body = new OversizedRequestBody();

        await service.HandleSpeakAsync(oversized);

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, oversized.Response.StatusCode);
    }

    [Theory]
    [InlineData("\"次の文\"", StatusCodes.Status200OK)]
    [InlineData("null", StatusCodes.Status503ServiceUnavailable)]
    [InlineData("\"\"", StatusCodes.Status503ServiceUnavailable)]
    [InlineData("{invalid}", StatusCodes.Status503ServiceUnavailable)]
    public async Task Speak_StreamingValidatesFollowingSentencesAndKeepsPlayedSpeech(string next, int expectedStatus)
    {
        using var guard = new SpeechActivityGuard(_ => { });
        var tts = new FakeTtsClient();
        await using var queue = new SpeechPlaybackQueue(tts, new FakeAudioPlayer(), guard);
        var service = new MouthApiService(queue, guard, Token);
        var request = new SpeakRequest(Guid.NewGuid(), DateTimeOffset.UtcNow, "最初の文");
        var context = NewStreamingContext(request, next);

        await service.HandleSpeakAsync(context);

        Assert.Equal(expectedStatus, context.Response.StatusCode);
        Assert.True(guard.IsSpeaking);
        Assert.Equal(expectedStatus == StatusCodes.Status200OK
            ? new[] { "最初の文", "次の文" } : new[] { "最初の文" }, tts.Texts);
        var duplicate = NewStreamingContext(request, next);
        await service.HandleSpeakAsync(duplicate);
        Assert.Equal(StatusCodes.Status409Conflict, duplicate.Response.StatusCode);
    }

    [Fact]
    public async Task Speak_StreamingRequiresAuthenticationAndBoundsTotalText()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        var tts = new FakeTtsClient();
        await using var queue = new SpeechPlaybackQueue(tts, new FakeAudioPlayer(), guard);
        var service = new MouthApiService(queue, guard, Token);
        var request = new SpeakRequest(Guid.NewGuid(), DateTimeOffset.UtcNow, "first");
        var unauthorized = NewStreamingContext(request, "\"second\"");
        unauthorized.Request.Headers.Authorization = "";
        await service.HandleSpeakAsync(unauthorized);
        Assert.Equal(StatusCodes.Status401Unauthorized, unauthorized.Response.StatusCode);
        Assert.Empty(tts.Texts);

        var oversized = NewStreamingContext(request, JsonSerializer.Serialize(new string('x', 4096)));
        await service.HandleSpeakAsync(oversized);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, oversized.Response.StatusCode);
        Assert.Equal(new[] { "first" }, tts.Texts);
    }

    private static DefaultHttpContext NewStreamingContext(SpeakRequest request, string next)
    {
        var context = NewContext();
        context.Request.ContentType = "application/x-ndjson; charset=utf-8";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n" + next + "\n"));
        return context;
    }

    private static SpeechPlaybackQueue CreateQueue(SpeechActivityGuard guard) =>
        new(new FakeTtsClient(), new FakeAudioPlayer(), guard);

    private static DefaultHttpContext NewContext(SpeakRequest? request = null, bool withToken = true)
    {
        var context = new DefaultHttpContext();
        if (withToken)
            context.Request.Headers.Authorization = string.Concat("Bearer ", Token);
        if (request is not null)
        {
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request)));
        }
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed class FakeTtsClient : ITextToSpeechClient
    {
        public VoiceSettings? Settings { get; private set; }
        public List<string> Texts { get; } = [];
        public Task<byte[]> SynthesizeAsync(string text, CancellationToken cancellationToken = default)
        {
            Texts.Add(text);
            return Task.FromResult(new byte[] { 1, 2, 3 });
        }
        public Task<byte[]> SynthesizeAsync(string text, VoiceSettings? settings, CancellationToken cancellationToken = default)
        {
            Settings = settings;
            return SynthesizeAsync(text, cancellationToken);
        }

    }

    private sealed class FailingSecondTtsClient : ITextToSpeechClient
    {
        private int _count;
        public Task<byte[]> SynthesizeAsync(string text, CancellationToken cancellationToken = default) =>
            ++_count == 2
                ? Task.FromException<byte[]>(new InvalidOperationException("Synthesis failed."))
                : Task.FromResult(new byte[] { 1, 2, 3 });
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public string? Path { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Path = request.RequestUri?.AbsolutePath;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        }
    }

    private sealed class FakeAudioPlayer : IAudioPlayer
    {
        public TimeSpan GetDuration(ReadOnlyMemory<byte> wavAudio) => TimeSpan.FromMilliseconds(100);
        public Task PlayAsync(ReadOnlyMemory<byte> wavAudio, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class OversizedRequestBody : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(
                new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException<int>(
                new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

using System.Net;
using System.Text.Json;
using MouthSpike;
using Xunit;

namespace MouthSpike.Tests;

public sealed class IrodoriTtsClientTests
{
    [Fact]
    public async Task SynthesizeAsync_UsesBearerAuthenticationAndOpenAiSpeechRequest()
    {
        using var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);
        var client = new IrodoriTtsClient(
            httpClient,
            new Uri("http://127.0.0.1:9880"),
            "test-token",
            "test-model",
            "test-voice");

        var audio = await client.SynthesizeAsync("hello");

        Assert.Equal(new byte[] { 1, 2, 3 }, audio);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("/v1/audio/speech", handler.Path);
        Assert.Equal("Bearer", handler.AuthorizationScheme);
        Assert.Equal("test-token", handler.AuthorizationParameter);
        using var request = JsonDocument.Parse(handler.Body!);
        Assert.Equal("test-model", request.RootElement.GetProperty("model").GetString());
        Assert.Equal("hello", request.RootElement.GetProperty("input").GetString());
        Assert.Equal("test-voice", request.RootElement.GetProperty("voice").GetString());
        Assert.Equal("wav", request.RootElement.GetProperty("response_format").GetString());
        Assert.False(request.RootElement.TryGetProperty("voice_caption", out _));
        Assert.False(request.RootElement.TryGetProperty("style_caption", out _));
        Assert.False(request.RootElement.TryGetProperty("seed", out _));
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

        Assert.Equal("/v1/audio/speech", handler.Path);
        Assert.Equal("Bearer", handler.AuthorizationScheme);
        using var request = JsonDocument.Parse(handler.Body!);
        Assert.Equal("元気な女の子の声。", request.RootElement.GetProperty("voice_caption").GetString());
        Assert.Equal("明るく話す。", request.RootElement.GetProperty("style_caption").GetString());
        Assert.Equal(42UL, request.RootElement.GetProperty("seed").GetUInt64());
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

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }

        public string? Path { get; private set; }

        public string? AuthorizationScheme { get; private set; }

        public string? AuthorizationParameter { get; private set; }

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Method = request.Method;
            Path = request.RequestUri?.AbsolutePath;
            AuthorizationScheme = request.Headers.Authorization?.Scheme;
            AuthorizationParameter = request.Headers.Authorization?.Parameter;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3])
            };
        }
    }
}

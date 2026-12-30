using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IntegrationConsole;
using MouthSpike;

namespace IntegrationConsole.Tests;

public sealed class MouthClientTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfiguredFixedVoiceIsSentForBothPlaybackModes(bool streaming)
    {
        var settings = ConsoleVoiceSettings.FromEnvironment(key => key switch
        {
            "INTEGRATION_VOICE_CAPTION" => "指定声",
            "INTEGRATION_STYLE_CAPTION" => "指定口調",
            "INTEGRATION_VOICE_SEED" => "18446744073709551615",
            _ => null
        });
        using var handler = new SpeakHandler();
        using var client = new MouthClient("test-token", httpClient: new HttpClient(handler),
            voiceSettings: settings, log: _ => { });
        if (streaming)
            await client.SpeakStreamingAsync(Guid.NewGuid(), Sentences(), CancellationToken.None);
        else
            await client.SpeakAsync(Guid.NewGuid(), DateTimeOffset.UtcNow, "こんにちは", CancellationToken.None);

        using var request = JsonDocument.Parse(handler.Body!.Split('\n')[0]);
        Assert.Equal("指定声", request.RootElement.GetProperty("voiceCaption").GetString());
        Assert.Equal("指定口調", request.RootElement.GetProperty("styleCaption").GetString());
        Assert.Equal(ulong.MaxValue, request.RootElement.GetProperty("seed").GetUInt64());
        Assert.False(request.RootElement.GetProperty("randomSeed").GetBoolean());
    }

    [Fact]
    public async Task HumidityStyleOverridesConfiguredFallback()
    {
        using var handler = new SpeakHandler();
        var currentStyle = "レベル別口調";
        using var client = new MouthClient("test-token", httpClient: new HttpClient(handler),
            voiceSettings: new ConsoleVoiceSettings("指定声", "予備口調", 123),
            styleCaptionProvider: () => currentStyle, log: _ => { });
        await client.SpeakAsync(Guid.NewGuid(), DateTimeOffset.UtcNow, "こんにちは", CancellationToken.None);
        using var request = JsonDocument.Parse(handler.Body!);
        Assert.Equal(currentStyle, request.RootElement.GetProperty("styleCaption").GetString());
        Assert.Equal(123UL, request.RootElement.GetProperty("seed").GetUInt64());
    }

    [Theory]
    [InlineData("INTEGRATION_VOICE_SEED", "-1")]
    [InlineData("INTEGRATION_VOICE_SEED", "random")]
    [InlineData("INTEGRATION_VOICE_CAPTION", " ")]
    [InlineData("INTEGRATION_STYLE_CAPTION", "")]
    public void InvalidLocalVoiceSettingsAreRejected(string name, string value)
    {
        Assert.Throws<ArgumentException>(() => ConsoleVoiceSettings.FromEnvironment(key => key == name ? value : null));
    }

    private static async IAsyncEnumerable<string> Sentences()
    {
        yield return "こんにちは";
        await Task.CompletedTask;
    }

    [Fact]
    public async Task SpeakAsync_FixedModeSendsApprovedDefaults()
    {
        using var handler = new SpeakHandler();
        using var http = new HttpClient(handler);
        var logs = new List<string>();
        using var client = new MouthClient("test-token", httpClient: http, log: logs.Add);

        var response = await client.SpeakAsync(Guid.NewGuid(), DateTimeOffset.UtcNow,
            "こんにちは", CancellationToken.None);

        Assert.Equal("/speak", handler.Path);
        Assert.Equal("Bearer", handler.AuthorizationScheme);
        Assert.Equal("test-token", handler.AuthorizationParameter);
        using var request = JsonDocument.Parse(handler.Body!);
        Assert.Equal(VoiceSettings.DefaultSeed, request.RootElement.GetProperty("seed").GetUInt64());
        Assert.Equal(VoiceSettings.DefaultSeed, response.Seed);
        Assert.False(request.RootElement.GetProperty("randomSeed").GetBoolean());
        Assert.Equal(VoiceSettings.DefaultVoiceCaption,
            request.RootElement.GetProperty("voiceCaption").GetString());
        Assert.Equal(VoiceSettings.DefaultStyleCaption,
            request.RootElement.GetProperty("styleCaption").GetString());
        Assert.All(handler.Body!, character => Assert.InRange(character, '\0', '\x7f'));
        var diagnostic = Assert.Single(logs);
        Assert.Equal($"POST /speak request {handler.Body}", diagnostic);
        Assert.DoesNotContain("test-token", diagnostic);
    }

    [Fact]
    public async Task SpeakAsync_RandomModeRequestsGeneratedSeedWithSameCaptions()
    {
        using var handler = new SpeakHandler();
        using var http = new HttpClient(handler);
        var logs = new List<string>();
        using var client = new MouthClient("test-token", httpClient: http,
            voiceMode: ConsoleVoiceMode.Random, log: logs.Add);

        var response = await client.SpeakAsync(Guid.NewGuid(), DateTimeOffset.UtcNow,
            "こんにちは", CancellationToken.None);

        using var request = JsonDocument.Parse(handler.Body!);
        Assert.True(request.RootElement.GetProperty("randomSeed").GetBoolean());
        Assert.True(request.RootElement.GetProperty("seed").ValueKind is JsonValueKind.Null);
        Assert.Equal(VoiceSettings.DefaultVoiceCaption,
            request.RootElement.GetProperty("voiceCaption").GetString());
        Assert.Equal(VoiceSettings.DefaultStyleCaption,
            request.RootElement.GetProperty("styleCaption").GetString());
        Assert.Equal(987654321UL, response.Seed);
        Assert.Equal(ConsoleVoiceMode.Random, client.VoiceMode);
        Assert.Equal($"POST /speak request {handler.Body}", Assert.Single(logs));
    }

    [Fact]
    public async Task SpeakAsync_UsesConfiguredStyleWithoutChangingFixedVoiceOrSeed()
    {
        const string style = "親密で柔らかく話す。";
        using var handler = new SpeakHandler();
        using var client = new MouthClient("test-token", httpClient: new HttpClient(handler),
            styleCaption: style, log: _ => { });

        await client.SpeakAsync(Guid.NewGuid(), DateTimeOffset.UtcNow, "こんにちは", CancellationToken.None);

        using var request = JsonDocument.Parse(handler.Body!);
        Assert.Equal(style, request.RootElement.GetProperty("styleCaption").GetString());
        Assert.Equal(VoiceSettings.DefaultVoiceCaption,
            request.RootElement.GetProperty("voiceCaption").GetString());
        Assert.Equal(VoiceSettings.DefaultSeed, request.RootElement.GetProperty("seed").GetUInt64());
    }

    [Fact]
    public async Task SpeakAsync_UsesCurrentStyleForEachRequest()
    {
        var style = "明るく話す。";
        using var handler = new SpeakHandler();
        using var client = new MouthClient("test-token", httpClient: new HttpClient(handler),
            styleCaptionProvider: () => style, log: _ => { });
        await client.SpeakAsync(Guid.NewGuid(), DateTimeOffset.UtcNow, "こんにちは", CancellationToken.None);
        using (var first = JsonDocument.Parse(handler.Body!))
            Assert.Equal(style, first.RootElement.GetProperty("styleCaption").GetString());
        style = "親密に話す。";
        await client.SpeakAsync(Guid.NewGuid(), DateTimeOffset.UtcNow, "うん", CancellationToken.None);
        using var second = JsonDocument.Parse(handler.Body!);
        Assert.Equal(style, second.RootElement.GetProperty("styleCaption").GetString());
        Assert.Equal(VoiceSettings.DefaultSeed, second.RootElement.GetProperty("seed").GetUInt64());
        Assert.Equal(VoiceSettings.DefaultVoiceCaption, second.RootElement.GetProperty("voiceCaption").GetString());
    }

    private sealed class SpeakHandler : HttpMessageHandler
    {
        public string? Path { get; private set; }
        public string? AuthorizationScheme { get; private set; }
        public string? AuthorizationParameter { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Path = request.RequestUri?.AbsolutePath;
            AuthorizationScheme = request.Headers.Authorization?.Scheme;
            AuthorizationParameter = request.Headers.Authorization?.Parameter;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var json = JsonDocument.Parse(Body.Split('\n')[0]);
            var root = json.RootElement;
            var response = new SpeakResponse(
                root.GetProperty("id").GetGuid(), 1, 2,
                root.GetProperty("randomSeed").GetBoolean()
                    ? 987654321UL
                    : root.GetProperty("seed").GetUInt64(),
                root.GetProperty("voiceCaption").GetString()!,
                root.GetProperty("styleCaption").GetString()!, DateTimeOffset.UtcNow);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(response)
            };
        }
    }
}

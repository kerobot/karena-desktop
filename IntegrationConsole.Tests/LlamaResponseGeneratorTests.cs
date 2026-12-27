using System.Net;
using System.Text;
using System.Text.Json;
using Bridge;
using IntegrationConsole;

namespace IntegrationConsole.Tests;

public sealed class LlamaResponseGeneratorTests
{
    [Fact]
    public async Task SendsAuthenticatedRequestsWithPersonaAndSuccessfulHistory()
    {
        var handler = new FakeServer();
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler));
        var first = Incoming("カレナ、こんにちは");
        var response = await generator.GenerateAsync(first, CancellationToken.None);
        await generator.GenerateAsync(Incoming("元気？"), CancellationToken.None);

        Assert.Equal(first.Id, response.Id);
        Assert.Equal("mouth", response.Direction);
        Assert.Equal("元気だよ！", response.Text);
        Assert.All(handler.Requests, request => Assert.Equal(string.Concat("Bearer ", "llm-test"), request.Authorization));
        var chat = handler.Requests.Where(r => r.Path == "/v1/chat/completions").Last();
        using var json = JsonDocument.Parse(chat.Body);
        var messages = json.RootElement.GetProperty("messages");
        Assert.Equal(4, messages.GetArrayLength());
        Assert.Contains("けろ", messages[0].GetProperty("content").GetString());
        Assert.Equal("カレナ、こんにちは", messages[1].GetProperty("content").GetString());
        Assert.Equal("元気だよ！", messages[2].GetProperty("content").GetString());
        Assert.Equal(0.7, json.RootElement.GetProperty("temperature").GetDouble());
        Assert.Equal(0.9, json.RootElement.GetProperty("top_p").GetDouble());
        Assert.Equal(1.05, json.RootElement.GetProperty("repeat_penalty").GetDouble());
        Assert.Equal(256, json.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task TrimsWholeOldTurnsAndDoesNotSaveFailedTurns()
    {
        var handler = new FakeServer();
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler));
        await generator.GenerateAsync(Incoming("一番目"), CancellationToken.None);
        handler.FailChat = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => generator.GenerateAsync(Incoming("失敗"), CancellationToken.None));
        handler.FailChat = false;
        await generator.GenerateAsync(Incoming("二番目"), CancellationToken.None);
        handler.MaxMessages = 4;
        await generator.GenerateAsync(Incoming("三番目"), CancellationToken.None);

        using var json = JsonDocument.Parse(handler.Requests.Last(r => r.Path == "/v1/chat/completions").Body);
        var messages = json.RootElement.GetProperty("messages");
        Assert.Equal(4, messages.GetArrayLength());
        Assert.Equal("二番目", messages[1].GetProperty("content").GetString());
        Assert.Equal("三番目", messages[3].GetProperty("content").GetString());
        Assert.DoesNotContain("失敗", json.RootElement.ToString());
    }

    [Fact]
    public async Task OversizedCurrentTurnIsRejectedWithoutSendingChat()
    {
        var handler = new FakeServer { MaxMessages = 0 };
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler));
        await Assert.ThrowsAsync<InvalidDataException>(() => generator.GenerateAsync(Incoming("長い"), CancellationToken.None));
        Assert.DoesNotContain(handler.Requests, r => r.Path == "/v1/chat/completions");
    }

    [Theory]
    [InlineData(7904, true)]
    [InlineData(7905, false)]
    [InlineData(-1, false)]
    public async Task EnforcesInputBudgetWithResponseMargin(int tokenCount, bool accepted)
    {
        var handler = new FakeServer { TokenCount = tokenCount };
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler));
        if (accepted)
            await generator.GenerateAsync(Incoming("こんにちは"), CancellationToken.None);
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => generator.GenerateAsync(Incoming("こんにちは"), CancellationToken.None));
        Assert.Equal(accepted, handler.Requests.Any(r => r.Path == "/v1/chat/completions"));
    }

    [Fact]
    public async Task CapturesOnlyOnExplicitLookRequestAndDoesNotRetainImage()
    {
        var handler = new FakeServer();
        using var generator = new LlamaResponseGenerator("llm-test", "eye-test", new HttpClient(handler));
        await generator.GenerateAsync(Incoming("アニメを見てるよ"), CancellationToken.None);
        Assert.DoesNotContain(handler.Requests, r => r.Path == "/capture");
        await generator.GenerateAsync(Incoming("カレナ、見て！"), CancellationToken.None);
        var capture = Assert.Single(handler.Requests, r => r.Path == "/capture");
        Assert.Equal(string.Concat("Bearer ", "eye-test"), capture.Authorization);
        Assert.Contains("data:image/jpeg;base64,", handler.Requests.Last(r => r.Path == "/v1/chat/completions").Body);
        await generator.GenerateAsync(Incoming("ありがとう"), CancellationToken.None);
        Assert.DoesNotContain("data:image", handler.Requests.Last(r => r.Path == "/v1/chat/completions").Body);
    }

    [Fact]
    public async Task LookWithoutTokenDoesNotCaptureOrSendChat()
    {
        var handler = new FakeServer();
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler));
        await Assert.ThrowsAsync<InvalidOperationException>(() => generator.GenerateAsync(Incoming("見て"), CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    private static Utterance Incoming(string text) => new() { Id = Guid.NewGuid(), Text = text, Direction = "ear" };

    private sealed class FakeServer : HttpMessageHandler
    {
        public readonly List<(string Path, string? Authorization, string Body)> Requests = [];
        public bool FailChat { get; set; }
        public int MaxMessages { get; set; } = int.MaxValue;
        public int? TokenCount { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((path, request.Headers.Authorization?.ToString(), body));
            if (path == "/capture")
            {
                var content = new ByteArrayContent([1, 2, 3]);
                content.Headers.ContentType = new("image/jpeg");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            if (path == "/v1/chat/completions/input_tokens")
            {
                using var json = JsonDocument.Parse(body);
                var count = json.RootElement.GetProperty("messages").GetArrayLength();
                return Json(JsonSerializer.Serialize(new { input_tokens = TokenCount ?? (count > MaxMessages ? 8192 : 20) }));
            }
            if (path == "/v1/chat/completions")
                return FailChat ? new HttpResponseMessage(HttpStatusCode.InternalServerError) :
                    Json("""{"choices":[{"message":{"content":"元気だよ！"}}]}""");
            throw new InvalidOperationException(path);
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}

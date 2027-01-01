using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Bridge;
using IntegrationConsole;
using MouthSpike;
using Microsoft.AspNetCore.Http;

namespace IntegrationConsole.Tests;

public sealed class ChatConversationServiceTests
{
    [Fact]
    public async Task ResetApiRequiresAuthorizationAndResetsBeforeStatus()
    {
        var directory = Path.Combine(Path.GetTempPath(), "karena-chat-test-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "state.json"),
                """{"intimacy":8,"experienceStage":"bonded"}""");
            var memory = PersonalityMemory.Load(directory);
            memory.BeginHumidityTurn("キスして");
            using var generator = new LlamaResponseGenerator("llm-test", memory: memory);
            using var mouth = new MouthClient("mouth-test",
                httpClient: new HttpClient(new FakeMouthHandler()), log: _ => { });
            var hub = new EarEventHub();
            hub.Publish(new Utterance { Id = Guid.NewGuid(), Direction = "ear", Text = "古い会話" });
            var service = new ChatConversationService(generator, mouth, memory, _ => { });
            var api = new EarEventApiService(hub, "test-token", service, null);
            var denied = new DefaultHttpContext();
            await api.HandleResetAsync(denied);
            Assert.Equal(StatusCodes.Status401Unauthorized, denied.Response.StatusCode);
            Assert.Equal(8, memory.State.Intimacy);
            Assert.False(Directory.Exists(Path.Combine(directory, "backups")));

            var allowed = new DefaultHttpContext();
            allowed.Request.Headers.Authorization = string.Concat("Bearer ", "test-token");
            await api.HandleResetAsync(allowed);
            Assert.Equal(StatusCodes.Status204NoContent, allowed.Response.StatusCode);
            var status = await service.GetStatusAsync(CancellationToken.None);
            Assert.Equal(0, status.Intimacy);
            Assert.Equal("normal", status.HumidityLevel);
            Assert.Equal(0, status.SceneStrength);
            Assert.Equal("normal", status.Expression);
            Assert.Equal(0, status.PlaybackLevel);
            Assert.Equal("closed", status.MouthShape);
            Assert.False(hub.Reader.TryRead(out _));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task StatusReportsCurrentHumidityIndexForCustomLevelsAndScene()
    {
        var directory = Path.Combine(Path.GetTempPath(), "karena-chat-test-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "state.json"),
                """{"intimacy":0,"experienceStage":"close"}""");
            File.WriteAllText(Path.Combine(directory, "humidity.json"),
                """{"levels":[{"name":"base","minimumIntimacy":0,"styleCaption":"明るく","maximumTagStrength":0},{"name":"custom","minimumIntimacy":5,"styleCaption":"特別に","maximumTagStrength":2}],"tagStrengths":{"<breathy>":2}}""");
            var memory = PersonalityMemory.Load(directory);
            using var mouth = new MouthClient("mouth-test",
                httpClient: new HttpClient(new FakeMouthHandler()), log: _ => { });
            var service = new ChatConversationService(new FakeConversationGenerator(), mouth, memory, _ => { });

            var baseline = await service.GetStatusAsync(CancellationToken.None);
            Assert.Equal("base", baseline.HumidityLevel);
            Assert.Equal(0, baseline.HumidityIndex);

            memory.BeginHumidityTurn("抱きしめて");
            var scene = await service.GetStatusAsync(CancellationToken.None);
            Assert.Equal("custom", scene.HumidityLevel);
            Assert.Equal(1, scene.HumidityIndex);
            Assert.False(scene.IsSpeaking);

            memory.BeginHumidityTurn("おはよう！");
            Assert.Equal(0, (await service.GetStatusAsync(CancellationToken.None)).HumidityIndex);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task StatusClassifiesCustomHumidityByIndexInsteadOfTagStrengthCeiling()
    {
        var directory = Path.Combine(Path.GetTempPath(), "karena-chat-test-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "state.json"),
                """{"intimacy":5,"experienceStage":"close"}""");
            File.WriteAllText(Path.Combine(directory, "humidity.json"),
                """{"levels":[{"name":"base","minimumIntimacy":0,"styleCaption":"自然に","maximumTagStrength":0},{"name":"custom","minimumIntimacy":5,"styleCaption":"柔らかく","maximumTagStrength":2}]}""");
            var memory = PersonalityMemory.Load(directory);
            using var mouth = new MouthClient("mouth-test",
                httpClient: new HttpClient(new FakeMouthHandler()), log: _ => { });
            var service = new ChatConversationService(new FakeConversationGenerator(), mouth, memory, _ => { });

            var status = await service.GetStatusAsync(CancellationToken.None);

            Assert.Equal(1, status.HumidityIndex);
            Assert.Equal(0, status.SceneStrength);
            Assert.Equal("blushing", status.Expression);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task StatusUsesPlaybackActivityInsteadOfSpeechGuardTail()
    {
        var directory = Path.Combine(Path.GetTempPath(), "karena-chat-test-" + Guid.NewGuid());
        var memory = PersonalityMemory.Load(directory);
        var handler = new FakeMouthHandler();
        using var mouth = new MouthClient("mouth-test",
            httpClient: new HttpClient(handler), log: _ => { });
        var service = new ChatConversationService(new FakeConversationGenerator(), mouth, memory, _ => { });
        var now = DateTimeOffset.UtcNow;
        try
        {
            handler.Status = new GuardSnapshot(true, now.AddSeconds(1), now, [],
                IsPlaybackActive: false);
            Assert.False((await service.GetStatusAsync(CancellationToken.None)).IsSpeaking);
            Assert.True(handler.Status.IsSpeaking);

            handler.Status = handler.Status with { IsPlaybackActive = true, PlaybackLevel = 0.5f };
            var active = await service.GetStatusAsync(CancellationToken.None);
            Assert.True(active.IsSpeaking);
            Assert.Equal(0.5f, active.PlaybackLevel);
            Assert.Equal("open", active.MouthShape);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, "closed")]
    [InlineData(0.079f, "closed")]
    [InlineData(0.08f, "small")]
    [InlineData(0.349f, "small")]
    [InlineData(0.35f, "open")]
    [InlineData(1, "open")]
    public void MouthShapeSelector_UsesPlaybackLevelThresholds(float level, string expected) =>
        Assert.Equal(expected, MouthShapeSelector.Select(level));

    [Fact]
    public async Task TextTurnPublishesSeparateNarrationAndStreamsOnlyDialogueWithFixedVoice()
    {
        var directory = Path.Combine(Path.GetTempPath(), "karena-chat-test-" + Guid.NewGuid());
        var memory = PersonalityMemory.Load(directory);
        var generator = new FakeConversationGenerator();
        var handler = new FakeMouthHandler();
        using var mouth = new MouthClient("mouth-test", httpClient: new HttpClient(handler), log: _ => { },
            styleCaptionProvider: () => memory.StyleCaption);
        var events = new List<Utterance>();
        var service = new ChatConversationService(generator, mouth, memory, events.Add);
        try
        {
            await service.SubmitTextAsync("  こんにちは  ", CancellationToken.None);

            Assert.Equal(new[] { "ear", "narration", "mouth" }, events.Select(item => item.Direction));
            Assert.Equal("こんにちは", events[0].Text);
            Assert.Equal("窓から夕日が差し込む。", events[1].Text);
            Assert.Equal("おかえり、あなた！", events[2].Text);
            Assert.Equal("こんにちは", generator.Incoming!.Text);

            var spoken = Assert.Single(handler.SpeechRequests);
            Assert.Equal("おかえり、あなた！", spoken.Text);
            Assert.Equal(VoiceSettings.DefaultSeed, spoken.Seed);
            Assert.Equal(VoiceSettings.DefaultVoiceCaption, spoken.VoiceCaption);
            Assert.Equal(memory.StyleCaption, spoken.StyleCaption);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class FakeConversationGenerator : IConversationStreamingResponseGenerator
    {
        public bool StreamingEnabled => true;
        public Utterance? Incoming { get; private set; }

        public Task<Utterance> GenerateAsync(Utterance incoming, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Utterance> GenerateConversationAsync(Utterance incoming,
            Func<string, CancellationToken, Task> onNarration, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async Task<StreamingGenerationResult> GenerateStreamingAsync(
            Utterance incoming, Func<string, CancellationToken, Task> onSentence,
            CancellationToken cancellationToken) =>
            await GenerateConversationStreamingAsync(incoming, (_, _) => Task.CompletedTask,
                onSentence, cancellationToken);

        public async Task<StreamingGenerationResult> GenerateConversationStreamingAsync(
            Utterance incoming, Func<string, CancellationToken, Task> onNarration,
            Func<string, CancellationToken, Task> onSentence, CancellationToken cancellationToken)
        {
            Incoming = incoming;
            await onNarration("窓から夕日が差し込む。", cancellationToken);
            await onSentence("おかえり、あなた！", cancellationToken);
            return new StreamingGenerationResult(new Utterance
            {
                Id = incoming.Id,
                Direction = "mouth",
                Text = "おかえり、あなた！"
            }, 1, 2, 3);
        }
    }

    private sealed class FakeMouthHandler : HttpMessageHandler
    {
        public List<SpeakRequest> SpeechRequests { get; } = [];
        public GuardSnapshot Status { get; set; } =
            new(false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, []);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/status")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(Status)
                };

            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var firstLine = body.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0];
            var speech = JsonSerializer.Deserialize<SpeakRequest>(firstLine,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            SpeechRequests.Add(speech);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new SpeakResponse(speech.Id, 10, 20, speech.Seed ?? 0,
                    speech.VoiceCaption ?? "", speech.StyleCaption ?? "", DateTimeOffset.UtcNow))
            };
        }
    }
}

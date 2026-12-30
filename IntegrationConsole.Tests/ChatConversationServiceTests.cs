using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Bridge;
using IntegrationConsole;
using MouthSpike;

namespace IntegrationConsole.Tests;

public sealed class ChatConversationServiceTests
{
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
            Assert.Equal("おかえり、けろ！", events[2].Text);
            Assert.Equal("こんにちは", generator.Incoming!.Text);

            var spoken = Assert.Single(handler.SpeechRequests);
            Assert.Equal("おかえり、けろ！", spoken.Text);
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
            await onSentence("おかえり、けろ！", cancellationToken);
            return new StreamingGenerationResult(new Utterance
            {
                Id = incoming.Id,
                Direction = "mouth",
                Text = "おかえり、けろ！"
            }, 1, 2, 3);
        }
    }

    private sealed class FakeMouthHandler : HttpMessageHandler
    {
        public List<SpeakRequest> SpeechRequests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/status")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new GuardSnapshot(false, DateTimeOffset.UtcNow,
                        DateTimeOffset.UtcNow, []))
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

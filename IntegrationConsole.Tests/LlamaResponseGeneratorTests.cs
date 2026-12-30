using System.Net;
using System.Text;
using System.Text.Json;
using Bridge;
using IntegrationConsole;

namespace IntegrationConsole.Tests;

public sealed class LlamaResponseGeneratorTests
{
    [Fact]
    public async Task ResetClearsShortTermHistoryBeforeNextTurn()
    {
        var handler = new FakeServer();
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler));
        await generator.GenerateAsync(Incoming("以前の会話"), CancellationToken.None);
        await generator.ResetMemoryAsync(CancellationToken.None);
        await generator.GenerateAsync(Incoming("新しい会話"), CancellationToken.None);

        using var chat = JsonDocument.Parse(handler.Requests.Last(r => r.Path == "/v1/chat/completions").Body);
        var messages = chat.RootElement.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("新しい会話", messages[1].GetProperty("content").GetString());
        Assert.DoesNotContain("以前の会話", chat.RootElement.ToString());
    }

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
        Assert.Equal("none", json.RootElement.GetProperty("reasoning_effort").GetString());
        Assert.False(json.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        using var countRequest = JsonDocument.Parse(handler.Requests.Last(r => r.Path.EndsWith("/input_tokens")).Body);
        Assert.Equal("none", countRequest.RootElement.GetProperty("reasoning_effort").GetString());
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

    [Fact]
    public async Task UsesContentRatherThanReasoningAndAcceptsLengthFinish()
    {
        var handler = new FakeServer();
        handler.ChatResponses.Enqueue("""{"choices":[{"finish_reason":"length","message":{"content":"こんにちは！","reasoning_content":"private reasoning"}}]}""");
        var logs = new List<string>();
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler), log: logs.Add);
        var response = await generator.GenerateAsync(Incoming("hello"), CancellationToken.None);
        Assert.Equal("こんにちは！", response.Text);
        Assert.Empty(logs);
    }

    [Fact]
    public async Task StreamsOnlyDeltaContentAndSendsCompletedSentences()
    {
        var handler = new FakeServer();
        handler.StreamResponses.Enqueue(
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"ignore this\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"短い。これは二十文字を十分に超えるので確定する。\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"最後は残りとして送る\"}}]}\n\n" +
            "data: [DONE]\n\n");
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler));
        var sentences = new List<string>();

        var result = await generator.GenerateStreamingAsync(Incoming("hello"),
            (sentence, _) =>
            {
                sentences.Add(sentence);
                return Task.CompletedTask;
            }, CancellationToken.None);

        Assert.Equal("短い。これは二十文字を十分に超えるので確定する。最後は残りとして送る", result.Response.Text);
        Assert.Equal(new[] { "短い。これは二十文字を十分に超えるので確定する。", "最後は残りとして送る" }, sentences);
        Assert.True(result.FirstTokenMilliseconds >= 0);
        Assert.True(result.FirstSentenceMilliseconds >= result.FirstTokenMilliseconds);
        Assert.True(result.GenerationMilliseconds >= result.FirstSentenceMilliseconds);
        var chat = handler.Requests.Single(r => r.Path == "/v1/chat/completions");
        using var json = JsonDocument.Parse(chat.Body);
        Assert.True(json.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal(string.Concat("Bearer ", "llm-test"), chat.Authorization);
        Assert.DoesNotContain("ignore this", result.Response.Text);
    }

    [Fact]
    public async Task StructuredStreamingDisplaysNarrationAndSpeaksOnlyDialogue()
    {
        var handler = new FakeServer();
        handler.StreamResponses.Enqueue(
            "data: {\"choices\":[{\"delta\":{\"content\":\"【地の文】部屋に夕日が差し込んで、カレナが笑顔で振り返る。\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"【会話】おかえり、けろ！今日も会えてうれしいよ。\"}}]}\n\n" +
            "data: [DONE]\n\n");
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler));
        var narration = new List<string>();
        var spoken = new List<string>();

        var result = await generator.GenerateConversationStreamingAsync(Incoming("こんにちは"),
            (text, _) =>
            {
                narration.Add(text);
                return Task.CompletedTask;
            },
            (sentence, _) =>
            {
                spoken.Add(sentence);
                return Task.CompletedTask;
            }, CancellationToken.None);

        Assert.Equal("部屋に夕日が差し込んで、カレナが笑顔で振り返る。", Assert.Single(narration));
        Assert.Equal(new[] { "おかえり、けろ！今日も会えてうれしいよ。" }, spoken);
        Assert.Equal(string.Concat(spoken), result.Response.Text);
    }

    [Fact]
    public async Task StreamingTagsChangeHumidityBeforeFirstSentenceAndNextTurnResetsIt()
    {
        var directory = Path.Combine(Path.GetTempPath(), "karena-memory-test-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "state.json"),
                """{"intimacy":0,"experienceStage":"close"}""");
            var memory = PersonalityMemory.Load(directory);
            var handler = new FakeServer();
            handler.StreamResponses.Enqueue(
                "data: {\"choices\":[{\"delta\":{\"content\":\"<bre\"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"athy>一緒にいるととても安心するよ。\"}}]}\n\n" +
                "data: [DONE]\n\n");
            using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler),
                memory: memory, historyCompressionEnabled: false);
            string? firstStyle = null;
            var result = await generator.GenerateStreamingAsync(Incoming("甘えたい"), (_, _) =>
            {
                firstStyle ??= memory.StyleCaption;
                return Task.CompletedTask;
            }, CancellationToken.None);
            Assert.StartsWith("<breathy>", result.Response.Text);
            Assert.Equal(PersonalityMemory.HumidityConfiguration.Default.Levels[2].StyleCaption, firstStyle);
            await generator.GenerateAsync(Incoming("おはよう"), CancellationToken.None);
            Assert.Equal("normal", memory.CurrentHumidityLevel);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task StreamingRetryDiscardsIncompleteTagAndFallsBackToBaselineOnFailure()
    {
        var directory = Path.Combine(Path.GetTempPath(), "karena-memory-test-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "state.json"),
                """{"intimacy":0,"experienceStage":"close"}""");
            var memory = PersonalityMemory.Load(directory);
            var handler = new FakeServer();
            var broken = "data: {\"choices\":[{\"delta\":{\"content\":\"<sh\"}}]}\n\n" +
                "data: {invalid}\n\n";
            handler.StreamResponses.Enqueue(broken);
            handler.StreamResponses.Enqueue(
                "data: {\"choices\":[{\"delta\":{\"content\":\"こんにちは！\"}}]}\n\n" +
                "data: [DONE]\n\n");
            handler.StreamResponses.Enqueue(broken);
            handler.StreamResponses.Enqueue(broken);
            using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler),
                memory: memory, log: _ => { }, historyCompressionEnabled: false);
            var response = await generator.GenerateStreamingAsync(Incoming("こんにちは"),
                (_, _) => Task.CompletedTask, CancellationToken.None);
            Assert.Equal("こんにちは！", response.Response.Text);
            string? fallbackStyle = null;
            await generator.GenerateStreamingAsync(Incoming("抱きしめて"), (_, _) =>
            {
                fallbackStyle = memory.StyleCaption;
                return Task.CompletedTask;
            }, CancellationToken.None);
            Assert.Equal(PersonalityMemory.HumidityConfiguration.Default.Levels[0].StyleCaption, fallbackStyle);
            Assert.Equal("normal", memory.CurrentHumidityLevel);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task StreamingFailurePreservesPartialHistoryAndDoesNotSendLaterSentences()
    {
        var handler = new FakeServer();
        handler.StreamResponses.Enqueue(
            "data: {\"choices\":[{\"delta\":{\"content\":\"最初の文章は十分な長さがあるのでここで確定します。\"}}]}\n\n" +
            "data: {not-json}\n\n");
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler));
        var sentences = new List<string>();

        var exception = await Assert.ThrowsAsync<StreamingGenerationException>(() =>
            generator.GenerateStreamingAsync(Incoming("hello"), (sentence, _) =>
            {
                sentences.Add(sentence);
                return Task.CompletedTask;
            }, CancellationToken.None));

        Assert.Equal("最初の文章は十分な長さがあるのでここで確定します。", exception.PartialText);
        Assert.Equal(new[] { exception.PartialText }, sentences);
        handler.DefaultChatResponse = """{"choices":[{"message":{"content":"次の返事"}}]}""";
        await generator.GenerateAsync(Incoming("next"), CancellationToken.None);
        using var request = JsonDocument.Parse(handler.Requests.Last(r => r.Path == "/v1/chat/completions").Body);
        Assert.Equal(exception.PartialText, request.RootElement.GetProperty("messages")[2].GetProperty("content").GetString());
    }

    [Fact]
    public async Task DisabledStreamingUsesLegacyNonStreamingGeneration()
    {
        var handler = new FakeServer();
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler),
            streamingEnabled: false);

        var result = await generator.GenerateAsync(Incoming("hello"), CancellationToken.None);

        Assert.False(generator.StreamingEnabled);
        Assert.Equal("元気だよ！", result.Text);
        using var request = JsonDocument.Parse(handler.Requests.Single(r => r.Path == "/v1/chat/completions").Body);
        Assert.False(request.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task SavesBrainGeneratedSummaryAndGraduallyUpdatesRelationshipState()
    {
        var directory = Path.Combine(Path.GetTempPath(), "karena-memory-test-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            _ = PersonalityMemory.Load(directory);
            File.WriteAllText(Path.Combine(directory, "state.json"),
                """{"intimacy":1,"experienceStage":"familiar","likes":[],"dislikes":[],"shynessInterestBalance":50,"notes":""}""");
            var memory = PersonalityMemory.Load(directory);
            var handler = new FakeServer();
            handler.ChatResponses.Enqueue(Completion("うれしいよ！"));
            var summaryPayload = JsonSerializer.Serialize(new
            {
                summary = "一緒に紅茶を飲む約束をした。",
                state = new
                {
                    intimacy = 80,
                    experienceStage = "close",
                    likes = new[] { "紅茶" },
                    dislikes = Array.Empty<string>(),
                    shynessInterestBalance = 80,
                    notes = "次は一緒に飲む"
                }
            });
            handler.ChatResponses.Enqueue(Completion("要約結果です:\n```json\n" + summaryPayload + "\n```\n以上です。"));
            using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler),
                memory: memory);

            await generator.GenerateAsync(Incoming("紅茶が好き"), CancellationToken.None);
            await generator.CompleteConversationAsync(CancellationToken.None);

            Assert.Contains("一緒に紅茶を飲む約束", File.ReadAllText(Path.Combine(directory, "summaries.jsonl")));
            using var state = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "state.json")));
            Assert.Equal(2, state.RootElement.GetProperty("intimacy").GetInt32());
            Assert.Equal("close", state.RootElement.GetProperty("experienceStage").GetString());
            Assert.Equal(51, state.RootElement.GetProperty("shynessInterestBalance").GetInt32());
            Assert.Equal("shy", memory.CurrentHumidityLevel);
            using var request = JsonDocument.Parse(
                handler.Requests.Last(request => request.Path == "/v1/chat/completions").Body);
            var messages = request.RootElement.GetProperty("messages");
            Assert.Contains("要約", messages[messages.GetArrayLength() - 1]
                .GetProperty("content").GetString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RemovesUnapprovedTagsBeforeSpeakingAndRetainingResponse()
    {
        var directory = Path.Combine(Path.GetTempPath(), "karena-memory-test-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var memory = PersonalityMemory.Load(directory);
            var handler = new FakeServer();
            handler.ChatResponses.Enqueue(Completion("<bright>こんにちは</bright><unknown>危険</unknown>"));
            handler.ChatResponses.Enqueue(Completion("次の返事"));
            var logs = new List<string>();
            using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler),
                memory: memory, log: logs.Add);

            var first = await generator.GenerateAsync(Incoming("こんにちは"), CancellationToken.None);
            await generator.GenerateAsync(Incoming("続けて"), CancellationToken.None);

            Assert.Equal("<bright>こんにちは危険", first.Text);
            Assert.Contains(logs, message => message.Contains("humidity normal") && message.Contains("<bright>"));
            using var request = JsonDocument.Parse(
                handler.Requests.Last(item => item.Path == "/v1/chat/completions").Body);
            Assert.Equal(first.Text,
                request.RootElement.GetProperty("messages")[2].GetProperty("content").GetString());
            Assert.DoesNotContain("<unknown>", request.RootElement.GetProperty("messages").ToString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task DisabledMemoryUsesTheOriginalBuiltInPersona()
    {
        var directory = Path.Combine(Path.GetTempPath(), "karena-memory-test-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var memory = PersonalityMemory.Load(directory, enabled: false);
            var handler = new FakeServer();
            using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler),
                memory: memory);

            await generator.GenerateAsync(Incoming("こんにちは"), CancellationToken.None);

            using var request = JsonDocument.Parse(
                handler.Requests.Single(item => item.Path == "/v1/chat/completions").Body);
            Assert.Equal(
                "あなたはデスクトップに住むカレナ。太陽のように元気いっぱいでしっかり者。知識豊富でオタク文化やネットミームにも詳しく、けろのことが大好き。音声で聞きやすい自然な日本語で、短く1〜3文で答えて。\n" +
                "応答は必ず「【地の文】背景や状況描写【会話】カレナが実際に話す言葉」の順で出力してください。各見出しは一度だけ使い、見出し以外の前置きは付けず、話し方タグは会話部だけに付けてください。",
                request.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("<bright>任せて！今の二人の状況をまとめるね。\n\n【事実】[soft]紅茶を飲む約束をした。", "【事実】紅茶を飲む約束をした。")]
    [InlineData("一緒に紅茶を飲む約束をした。", "一緒に紅茶を飲む約束をした。")]
    public async Task CompressesOldTurnsAndRetainsConfiguredRecentTurns(string generatedSummary, string expectedSummary)
    {
        var handler = new FakeServer { TokenCount = 100, CompressionResponse = Completion(generatedSummary) };
        var logs = new List<string>();
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler), log: logs.Add,
            historyCompressionThreshold: 50, historyRecentTurns: 1);

        await generator.GenerateAsync(Incoming("昔の約束"), CancellationToken.None);
        await generator.GenerateAsync(Incoming("最近の話題"), CancellationToken.None);
        await generator.CompleteConversationAsync(CancellationToken.None);
        await generator.GenerateAsync(Incoming("続けて"), CancellationToken.None);

        using var request = JsonDocument.Parse(handler.Requests.Last(item =>
            item.Path == "/v1/chat/completions" && !IsCompressionRequest(item.Body)).Body);
        var messages = request.RootElement.GetProperty("messages");
        Assert.Equal(5, messages.GetArrayLength());
        Assert.StartsWith("これまでの会話の要約：", messages[1].GetProperty("content").GetString());
        Assert.Equal("これまでの会話の要約：" + expectedSummary, messages[1].GetProperty("content").GetString());
        Assert.Equal("最近の話題", messages[2].GetProperty("content").GetString());
        Assert.Equal("続けて", messages[4].GetProperty("content").GetString());
        Assert.Contains(logs, message => message.Contains("History compressed: 100 -> 100 tokens") &&
            message.Contains(expectedSummary) && !message.Contains("<bright>"));
        var compressionRequest = handler.Requests.First(item =>
            item.Path == "/v1/chat/completions" && IsCompressionRequest(item.Body));
        Assert.Contains("昔の約束", GetMessageTexts(compressionRequest.Body));
        Assert.DoesNotContain("最近の話題", GetMessageTexts(compressionRequest.Body));
        Assert.Contains("タグ・前置き・挨拶", GetMessageTexts(compressionRequest.Body));
    }

    [Fact]
    public async Task DoesNotCompressAtOrBelowTheConfiguredThreshold()
    {
        var handler = new FakeServer { TokenCount = 50 };
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler),
            historyCompressionThreshold: 50, historyRecentTurns: 1);

        await generator.GenerateAsync(Incoming("一つ目"), CancellationToken.None);
        await generator.GenerateAsync(Incoming("二つ目"), CancellationToken.None);
        await generator.CompleteConversationAsync(CancellationToken.None);

        Assert.DoesNotContain(handler.Requests, item =>
            item.Path == "/v1/chat/completions" && IsCompressionRequest(item.Body));
    }

    [Fact]
    public async Task CompressionDoesNotBlockTurnsAndKeepsTurnsAddedDuringCompression()
    {
        var compressionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeServer
        {
            TokenCount = 100,
            CompressionGate = compressionGate.Task,
            CompressionResponse = Completion("圧縮要約")
        };
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler),
            historyCompressionThreshold: 50, historyRecentTurns: 2);

        await generator.GenerateAsync(Incoming("最も古い話"), CancellationToken.None);
        await generator.GenerateAsync(Incoming("保持する話"), CancellationToken.None);
        await generator.GenerateAsync(Incoming("新しい話"), CancellationToken.None);
        await handler.CompressionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await generator.GenerateAsync(Incoming("圧縮中に追加"), CancellationToken.None);
        compressionGate.SetResult();
        await generator.CompleteConversationAsync(CancellationToken.None);
        await generator.GenerateAsync(Incoming("追加後"), CancellationToken.None);

        using var request = JsonDocument.Parse(handler.Requests.Last(item => item.Path == "/v1/chat/completions").Body);
        var messages = request.RootElement.GetProperty("messages");
        Assert.Contains("圧縮要約", GetMessageTexts(messages.ToString()));
        Assert.Contains("圧縮中に追加", GetMessageTexts(messages.ToString()));
        Assert.Equal("追加後", messages[messages.GetArrayLength() - 1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task CompressionFailureFallsBackToRecentRawTurns()
    {
        var handler = new FakeServer { TokenCount = 100, FailCompression = true };
        var logs = new List<string>();
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler), log: logs.Add,
            historyCompressionThreshold: 50, historyRecentTurns: 1);

        await generator.GenerateAsync(Incoming("古い会話"), CancellationToken.None);
        await generator.GenerateAsync(Incoming("直近会話"), CancellationToken.None);
        await generator.CompleteConversationAsync(CancellationToken.None);
        await generator.GenerateAsync(Incoming("次の会話"), CancellationToken.None);

        using var request = JsonDocument.Parse(handler.Requests.Last(item => item.Path == "/v1/chat/completions").Body);
        var messages = request.RootElement.GetProperty("messages");
        Assert.Equal(4, messages.GetArrayLength());
        Assert.Equal("直近会話", messages[1].GetProperty("content").GetString());
        Assert.Equal("次の会話", messages[3].GetProperty("content").GetString());
        Assert.DoesNotContain("古い会話", GetMessageTexts(messages.ToString()));
        Assert.Contains(logs, message => message.Contains("History compression failed"));
    }

    [Fact]
    public async Task CompressionWithOnlyPreambleAndTagsFallsBackToRecentTurns()
    {
        var handler = new FakeServer
        {
            TokenCount = 100,
            CompressionResponse = Completion("<bright>任せて！今の二人の状況をまとめるね。")
        };
        var logs = new List<string>();
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler), log: logs.Add,
            historyCompressionThreshold: 50, historyRecentTurns: 1);

        await generator.GenerateAsync(Incoming("古い会話"), CancellationToken.None);
        await generator.GenerateAsync(Incoming("直近会話"), CancellationToken.None);
        await generator.CompleteConversationAsync(CancellationToken.None);
        await generator.GenerateAsync(Incoming("次の会話"), CancellationToken.None);

        using var request = JsonDocument.Parse(handler.Requests.Last(item =>
            item.Path == "/v1/chat/completions" && !IsCompressionRequest(item.Body)).Body);
        var messages = request.RootElement.GetProperty("messages");
        Assert.Equal(4, messages.GetArrayLength());
        Assert.Equal("直近会話", messages[1].GetProperty("content").GetString());
        Assert.Contains(logs, message => message.Contains("History compression failed"));
    }

    [Fact]
    public async Task DisabledCompressionKeepsLegacyUncompressedHistory()
    {
        var handler = new FakeServer { TokenCount = 100 };
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler),
            historyCompressionEnabled: false, historyCompressionThreshold: 50, historyRecentTurns: 1);

        await generator.GenerateAsync(Incoming("一番目"), CancellationToken.None);
        await generator.GenerateAsync(Incoming("二番目"), CancellationToken.None);
        await generator.CompleteConversationAsync(CancellationToken.None);
        await generator.GenerateAsync(Incoming("三番目"), CancellationToken.None);

        using var request = JsonDocument.Parse(handler.Requests.Last(item => item.Path == "/v1/chat/completions").Body);
        var messages = request.RootElement.GetProperty("messages");
        Assert.Equal(6, messages.GetArrayLength());
        Assert.Contains("一番目", GetMessageTexts(messages.ToString()));
        Assert.DoesNotContain(handler.Requests, item =>
            item.Path == "/v1/chat/completions" && IsCompressionRequest(item.Body));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    public async Task RetriesEmptyContentWithoutSpeakingOrLoggingReasoning(string content)
    {
        var handler = new FakeServer();
        handler.ChatResponses.Enqueue("""{"choices":[{"finish_reason":"length","message":{"content":""" + content +
            ""","reasoning_content":"private reasoning"}}]}""");
        handler.ChatResponses.Enqueue("""{"choices":[{"finish_reason":"stop","message":{"content":"やっほー！"}}]}""");
        var logs = new List<string>();
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler), log: logs.Add);
        var response = await generator.GenerateAsync(Incoming("private input"), CancellationToken.None);
        Assert.Equal("やっほー！", response.Text);
        Assert.Equal(2, handler.Requests.Count(r => r.Path == "/v1/chat/completions"));
        var log = Assert.Single(logs);
        Assert.Contains("InvalidDataException", log);
        Assert.Contains("no usable response content", log);
        Assert.Contains("reasoning_content=string", log);
        Assert.Contains("finish_reason=length", log);
        Assert.Contains("Stack:", log);
        Assert.Contains("ParseResponse", log);
        Assert.DoesNotContain("private reasoning", log);
        Assert.DoesNotContain("private input", log);
        Assert.DoesNotContain("llm-test", log);
    }

    [Fact]
    public async Task RetryHttpFailureUsesFallbackWithoutRecordingTurn()
    {
        var handler = new FakeServer { FailChatAfter = 1 };
        handler.ChatResponses.Enqueue("""{"choices":[{"finish_reason":"length","message":{"content":null,"reasoning_content":"private reasoning"}}]}""");
        var logs = new List<string>();
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler), log: logs.Add);
        var result = await generator.GenerateAsync(Incoming("hello"), CancellationToken.None);
        Assert.Contains("もう一度", result.Text);
        Assert.Contains(logs, log => log.Contains("retry failed"));
        handler.FailChatAfter = null;
        await generator.GenerateAsync(Incoming("next"), CancellationToken.None);
        using var chat = JsonDocument.Parse(handler.Requests.Last(r => r.Path == "/v1/chat/completions").Body);
        Assert.Equal(2, chat.RootElement.GetProperty("messages").GetArrayLength());
    }

    [Theory]
    [InlineData("""{"choices":[{"finish_reason":"stop","message":{"content":null,"reasoning_content":"private reasoning"}}]}""", 2)]
    [InlineData("""{"choices":[{"finish_reason":"content_filter","message":{"content":"private answer"}}]}""", 1)]
    [InlineData("""{"choices":[{"finish_reason":"tool_calls","message":{"content":null}}]}""", 1)]
    [InlineData("""{"choices":[]}""", 1)]
    [InlineData("""{"choices":[{"message":{"content":{"secret":"private answer"}}}]}""", 2)]
    [InlineData("""{"choices":"private answer"}""", 1)]
    [InlineData("""{"choices":[{"finish_reason":"private answer","message":{"content":null}}]}""", 2)]
    [InlineData("""{"choices":[{"message":{"content":"private answer"}""", 1)]
    public async Task FallsBackSafelyAndDoesNotSaveFailedTurn(string body, int expectedCalls)
    {
        var handler = new FakeServer { DefaultChatResponse = body };
        var logs = new List<string>();
        using var generator = new LlamaResponseGenerator("llm-test", client: new HttpClient(handler), log: logs.Add);
        var response = await generator.GenerateAsync(Incoming("private input"), CancellationToken.None);
        Assert.Contains("もう一度", response.Text);
        Assert.Equal(expectedCalls, handler.Requests.Count(r => r.Path == "/v1/chat/completions"));
        Assert.All(logs, log =>
        {
            Assert.Contains("InvalidDataException:", log);
            Assert.Contains("Format:", log);
            Assert.Contains("Stack:", log);
            Assert.DoesNotContain("private", log);
            Assert.DoesNotContain("llm-test", log);
        });
        Assert.NotEmpty(logs);
        handler.DefaultChatResponse = """{"choices":[{"finish_reason":"stop","message":{"content":"元気！"}}]}""";
        await generator.GenerateAsync(Incoming("next"), CancellationToken.None);
        using var chat = JsonDocument.Parse(handler.Requests.Last(r => r.Path == "/v1/chat/completions").Body);
        Assert.Equal(2, chat.RootElement.GetProperty("messages").GetArrayLength());
    }

    private static Utterance Incoming(string text) => new() { Id = Guid.NewGuid(), Text = text, Direction = "ear" };

    private static string Completion(string content) => JsonSerializer.Serialize(new
    {
        choices = new[] { new { finish_reason = "stop", message = new { content } } }
    });

    private static bool IsCompressionRequest(string body)
    {
        using var json = JsonDocument.Parse(body);
        var messages = json.RootElement.GetProperty("messages");
        return messages[messages.GetArrayLength() - 1].GetProperty("content").GetString()
            ?.Contains("進行中の話題", StringComparison.Ordinal) == true;
    }

    private static string GetMessageTexts(string body)
    {
        using var json = JsonDocument.Parse(body);
        var messages = json.RootElement.ValueKind == JsonValueKind.Object
            ? json.RootElement.GetProperty("messages") : json.RootElement;
        return string.Join("\n", messages.EnumerateArray().Select(message =>
        {
            var content = message.GetProperty("content");
            return content.ValueKind == JsonValueKind.String ? content.GetString() : content.ToString();
        }));
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        public readonly List<(string Path, string? Authorization, string Body)> Requests = [];
        public bool FailChat { get; set; }
        public bool FailCompression { get; set; }
        public int? FailChatAfter { get; set; }
        public int MaxMessages { get; set; } = int.MaxValue;
        public int? TokenCount { get; set; }
        public TaskCompletionSource CompressionStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? CompressionGate { get; set; }
        public string CompressionResponse { get; set; } = Completion("会話を圧縮した要約");
        public Queue<string> ChatResponses { get; } = new();
        public Queue<string> StreamResponses { get; } = new();
        public string DefaultChatResponse { get; set; } = """{"choices":[{"message":{"content":"元気だよ！"}}]}""";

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
            {
                if (FailChat || (FailChatAfter.HasValue && Requests.Count(r => r.Path == path) > FailChatAfter))
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                using var requestJson = JsonDocument.Parse(body);
                var messages = requestJson.RootElement.GetProperty("messages");
                if (messages.GetArrayLength() > 0 &&
                    messages[messages.GetArrayLength() - 1].GetProperty("content") is { ValueKind: JsonValueKind.String } promptContent &&
                    promptContent.GetString()
                        ?.Contains("進行中の話題", StringComparison.Ordinal) == true)
                {
                    CompressionStarted.TrySetResult();
                    if (CompressionGate is not null)
                        await CompressionGate.WaitAsync(cancellationToken);
                    return FailCompression
                        ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                        : Json(CompressionResponse);
                }
                if (requestJson.RootElement.GetProperty("stream").GetBoolean())
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(StreamResponses.Dequeue(), Encoding.UTF8, "text/event-stream")
                    };
                return Json(ChatResponses.Count > 0 ? ChatResponses.Dequeue() : DefaultChatResponse);
            }
            throw new InvalidOperationException(path);
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}

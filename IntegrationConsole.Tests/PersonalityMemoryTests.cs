using System.Text.Json;
using IntegrationConsole;

namespace IntegrationConsole.Tests;

public sealed class PersonalityMemoryTests
{
    [Fact]
    public async Task ResetBacksUpMemoryAndPreservesPersonalityAndHumidity()
    {
        var directory = CreateDirectory();
        try
        {
            var memory = PersonalityMemory.Load(directory);
            var personaPath = Path.Combine(directory, "personality.txt");
            var humidityPath = Path.Combine(directory, "humidity.json");
            File.WriteAllText(personaPath, "編集した人格");
            var humidity = File.ReadAllText(humidityPath);
            var state = """{"intimacy":8,"experienceStage":"bonded","notes":"約束"}""";
            var summaries = JsonSerializer.Serialize(new PersonalityMemory.MemorySummary(DateTimeOffset.Now, "大切な記憶"));
            File.WriteAllText(Path.Combine(directory, "state.json"), state);
            File.WriteAllText(Path.Combine(directory, "summaries.jsonl"), summaries);
            var logs = new List<string>();
            memory = PersonalityMemory.Load(directory, log: logs.Add);
            memory.BeginHumidityTurn("キスして");

            await memory.ResetAsync(CancellationToken.None);

            var backup = Assert.Single(Directory.GetDirectories(Path.Combine(directory, "backups")));
            Assert.Equal(state, File.ReadAllText(Path.Combine(backup, "state.json")));
            Assert.Equal(summaries, File.ReadAllText(Path.Combine(backup, "summaries.jsonl")));
            Assert.Contains(logs, line => line.Contains(backup));
            Assert.Equal("編集した人格", File.ReadAllText(personaPath));
            Assert.Equal(humidity, File.ReadAllText(humidityPath));
            Assert.Equal(0, memory.State.Intimacy);
            Assert.Equal("new", memory.State.ExperienceStage);
            Assert.Equal(0, memory.CurrentSceneStrength);
            Assert.Equal("normal", memory.CurrentHumidityLevel);
            Assert.DoesNotContain("大切な記憶", memory.SystemPrompt);
            Assert.False(File.Exists(Path.Combine(directory, "summaries.jsonl")));
            var reloaded = PersonalityMemory.Load(directory);
            Assert.Equal(0, reloaded.State.Intimacy);
            Assert.Contains("編集した人格", reloaded.SystemPrompt);
            Assert.DoesNotContain("大切な記憶", reloaded.SystemPrompt);
            await memory.ResetAsync(CancellationToken.None);
            Assert.Equal(2, Directory.GetDirectories(Path.Combine(directory, "backups")).Length);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task ResetDoesNotChangeMemoryWhenBackupFails()
    {
        var directory = CreateDirectory();
        try
        {
            var state = """{"intimacy":8,"experienceStage":"bonded"}""";
            File.WriteAllText(Path.Combine(directory, "state.json"), state);
            var memory = PersonalityMemory.Load(directory);
            File.WriteAllText(Path.Combine(directory, "backups"), "blocked");
            await Assert.ThrowsAnyAsync<IOException>(() => memory.ResetAsync(CancellationToken.None));
            Assert.Equal(8, memory.State.Intimacy);
            Assert.Equal(state, File.ReadAllText(Path.Combine(directory, "state.json")));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void LoadsEditablePersonalityStateAndRecentSummaries()
    {
        var directory = CreateDirectory();
        try
        {
            var logs = new List<string>();
            _ = PersonalityMemory.Load(directory, log: logs.Add);
            Assert.Contains(logs, message => message.Contains("Default personality"));

            File.WriteAllText(Path.Combine(directory, "personality.txt"), "編集した人格");
            File.WriteAllText(Path.Combine(directory, "state.json"),
                """{"intimacy":4,"experienceStage":"close","likes":["紅茶"],"dislikes":["大きな音"],"shynessInterestBalance":45,"notes":"約束を守る"}""");
            File.WriteAllText(Path.Combine(directory, "summaries.jsonl"),
                JsonSerializer.Serialize(new PersonalityMemory.MemorySummary(
                    new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero), "一緒に紅茶を飲む約束をした。")) +
                Environment.NewLine);

            var memory = PersonalityMemory.Load(directory, summaryCount: 1);

            Assert.Contains("編集した人格", memory.SystemPrompt);
            Assert.Contains("現在の状態", memory.SystemPrompt);
            Assert.Contains("紅茶", memory.SystemPrompt);
            Assert.Contains("一緒に紅茶を飲む約束", memory.SystemPrompt);
            Assert.Equal("warm", memory.CurrentHumidityLevel);
            Assert.Equal(PersonalityMemory.HumidityConfiguration.Default.Levels[2].StyleCaption, memory.StyleCaption);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, "normal", 0)]
    [InlineData(1, "normal", 0)]
    [InlineData(2, "shy", 1)]
    [InlineData(4, "warm", 2)]
    [InlineData(8, "maximum", 3)]
    public void SelectsBaselineAtDefaultThresholds(int intimacy, string expected, int index)
    {
        var directory = CreateDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "state.json"),
                JsonSerializer.Serialize(new { intimacy, experienceStage = "bonded" }));
            var memory = PersonalityMemory.Load(directory);
            memory.BeginHumidityTurn("今日はいい天気だね！");
            Assert.Equal(expected, memory.CurrentHumidityLevel);
            Assert.Equal(index, memory.CurrentHumidityIndex);
            Assert.Equal(PersonalityMemory.HumidityConfiguration.Default.Levels[index].StyleCaption, memory.StyleCaption);
            Assert.Equal(index, memory.CurrentHumidityStrength);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void DefaultHumidityLevelsHaveDistinctCaptions()
    {
        var captions = PersonalityMemory.HumidityConfiguration.Default.Levels.Select(level => level.StyleCaption).ToArray();
        Assert.Equal(captions.Length, captions.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void SceneUsesStageContextAndTagsThenReturnsToBaseline()
    {
        var directory = CreateDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "state.json"),
                """{"intimacy":0,"experienceStage":"close"}""");
            var logs = new List<string>();
            var memory = PersonalityMemory.Load(directory, log: logs.Add);
            memory.BeginHumidityTurn("抱きしめて");
            Assert.Equal("warm", memory.CurrentHumidityLevel);
            Assert.Equal(2, memory.CurrentHumidityIndex);
            var warmStyle = memory.StyleCaption;
            Assert.Equal("<breathy>うん", memory.FilterResponse("<breathy>うん<unknown>", out _));
            memory.BeginHumidityTurn("そのまま", "抱きしめて", "<breathy>うん");
            Assert.Equal("warm", memory.CurrentHumidityLevel);
            memory.BeginHumidityTurn("今日は楽しかった！");
            Assert.Equal("normal", memory.CurrentHumidityLevel);
            Assert.Equal(0, memory.CurrentHumidityIndex);
            Assert.NotEqual(warmStyle, memory.StyleCaption);
            var filter = memory.CreateTagFilter();
            Assert.Equal("", filter.Append("<sh"));
            Assert.Equal("<shy>うん", filter.Append("y>うん"));
            Assert.Equal("shy", memory.CurrentHumidityLevel);
            Assert.Equal(new[] { "<shy>" }, memory.CurrentResponseTags);
            Assert.Equal("<soft>うん", filter.Append("<soft>うん"));
            Assert.Equal("shy", memory.CurrentHumidityLevel);
            memory.BeginHumidityTurn("もっと勉強しよう", "抱きしめて", "<breathy>うん");
            Assert.Equal("normal", memory.CurrentHumidityLevel);
            Assert.Empty(memory.CurrentResponseTags);
            memory.BeginHumidityTurn("おはよう！");
            Assert.Equal("normal", memory.CurrentHumidityLevel);
            Assert.Equal("うん", memory.FilterResponse("<moan>うん", out _));
            Assert.Equal("normal", memory.CurrentHumidityLevel);
            Assert.Contains(logs, entry => entry.Contains("scene strength 2") && entry.Contains("scene"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void NewStageLimitsSceneAndInvalidInputFallsBackToBaseline()
    {
        var directory = CreateDirectory();
        try
        {
            var logs = new List<string>();
            var memory = PersonalityMemory.Load(directory, log: logs.Add);
            memory.BeginHumidityTurn("キスして");
            Assert.Equal("shy", memory.CurrentHumidityLevel);
            Assert.Equal("うん", memory.FilterResponse("<moan>うん", out _));
            memory.BeginHumidityTurn(null);
            Assert.Equal("normal", memory.CurrentHumidityLevel);
            Assert.Contains(logs, entry => entry.Contains("fallback") && entry.Contains("scene strength 0"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("false")]
    public void SceneCanBeDisabledThroughEnvironment(string setting)
    {
        var directory = CreateDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "state.json"),
                """{"intimacy":2,"experienceStage":"bonded"}""");
            var memory = PersonalityMemory.FromEnvironment(key => key switch
            {
                "INTEGRATION_MEMORY_DIR" => directory,
                "INTEGRATION_HUMIDITY_SCENE" => setting,
                _ => null
            });
            memory.BeginHumidityTurn("キスして");
            Assert.Equal("shy", memory.CurrentHumidityLevel);
            Assert.Equal("うん", memory.FilterResponse("<moan>うん<unknown>", out _));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void CustomHumidityLevelsAndTagsRemainEditable()
    {
        var directory = CreateDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "state.json"),
                """{"intimacy":5,"experienceStage":"bonded"}""");
            File.WriteAllText(Path.Combine(directory, "humidity.json"),
                """{"levels":[{"name":"base","minimumIntimacy":0,"styleCaption":"明るく","maximumTagStrength":0},{"name":"custom","minimumIntimacy":5,"styleCaption":"特別に","maximumTagStrength":3}],"tagStrengths":{"<moan>":3}}""");
            var memory = PersonalityMemory.Load(directory);
            memory.BeginHumidityTurn("こんにちは");
            Assert.Equal("custom", memory.CurrentHumidityLevel);
            Assert.Equal(1, memory.CurrentHumidityIndex);
            Assert.Equal("特別に", memory.StyleCaption);
            Assert.Equal("<moan>うん", memory.FilterResponse("<moan>うん<unknown>", out _));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void FiltersUnknownAndOverLevelTagsAndUsesStateHumidity()
    {
        var directory = CreateDirectory();
        try
        {
            _ = PersonalityMemory.Load(directory);
            var normal = PersonalityMemory.Load(directory);

            var filtered = normal.FilterResponse(
                "<bright>こんにちは</bright><flustered>照れ</flustered><unknown>謎</unknown>", out var usedTags);

            Assert.Equal("<bright>こんにちは照れ謎", filtered);
            Assert.Equal(new[] { "<bright>" }, usedTags);

            var streamingFilter = normal.CreateTagFilter();
            filtered = streamingFilter.Append("数字は3<5、") +
                streamingFilter.Append("<bri") +
                streamingFilter.Append("ght>明るい</bright>、未完<unfinished") +
                streamingFilter.Complete();
            Assert.Equal("数字は3<5、<bright>明るい、未完<unfinished", filtered);

            File.WriteAllText(Path.Combine(directory, "state.json"),
                """{"intimacy":80,"experienceStage":"bonded","likes":[],"dislikes":[],"shynessInterestBalance":50,"notes":""}""");
            var maximum = PersonalityMemory.Load(directory);
            filtered = maximum.FilterResponse("<flustered>照れ</flustered>", out usedTags);

            Assert.Equal("maximum", maximum.CurrentHumidityLevel);
            Assert.Equal(PersonalityMemory.HumidityConfiguration.Default.Levels[3].StyleCaption, maximum.StyleCaption);
            Assert.Equal("<flustered>照れ", filtered);
            Assert.Equal(new[] { "<flustered>" }, usedTags);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task UnchangedRelationshipStateIsNotRewrittenAsAnUpdate()
    {
        var directory = CreateDirectory();
        try
        {
            var logs = new List<string>();
            var memory = PersonalityMemory.Load(directory, log: logs.Add);
            logs.Clear();
            var response = JsonSerializer.Serialize(new
            {
                summary = "穏やかに話した。",
                state = new
                {
                    intimacy = 0,
                    experienceStage = "new",
                    likes = Array.Empty<string>(),
                    dislikes = Array.Empty<string>(),
                    shynessInterestBalance = 50,
                    notes = ""
                }
            });

            await memory.SaveConversationAsync((_, _) => Task.FromResult(response), CancellationToken.None);

            Assert.DoesNotContain(logs, message => message.Contains("Relationship state updated"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("<bright>任せて！今の二人の状況をまとめるね。\n\n【事実】[soft]紅茶を飲む約束をした。", "【事実】紅茶を飲む約束をした。")]
    [InlineData("一緒に紅茶を飲む約束をした。", "一緒に紅茶を飲む約束をした。")]
    [InlineData("こんにちは！\r\n今日の会話を要約するね。\r\n<soft>【話題】散歩をした。", "【話題】散歩をした。")]
    [InlineData("<感情>散歩を[笑い]楽しんだ。</感情>", "散歩を楽しんだ。")]
    [InlineData("はい、紅茶が好きだと話した。\n次は一緒に飲む。", "はい、紅茶が好きだと話した。\n次は一緒に飲む。")]
    [InlineData("3<5 の話をした。", "3<5 の話をした。")]
    public async Task CleansSummaryBeforeSavingWithoutChangingOrdinaryText(string generatedSummary, string expectedSummary)
    {
        var directory = CreateDirectory();
        try
        {
            var memory = PersonalityMemory.Load(directory);
            string? prompt = null;
            var response = JsonSerializer.Serialize(new { summary = generatedSummary });

            await memory.SaveConversationAsync((request, _) =>
            {
                prompt = request;
                return Task.FromResult(response);
            }, CancellationToken.None);

            var entry = JsonSerializer.Deserialize<PersonalityMemory.MemorySummary>(
                File.ReadAllText(Path.Combine(directory, "summaries.jsonl")),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Equal(expectedSummary, entry!.Text);
            Assert.Contains(expectedSummary, memory.SystemPrompt);
            Assert.Contains("タグ・前置き・挨拶", prompt);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SummaryContainingOnlyPreambleAndTagsIsNotSaved()
    {
        var directory = CreateDirectory();
        try
        {
            var memory = PersonalityMemory.Load(directory);
            var response = JsonSerializer.Serialize(new { summary = "<bright>任せて！今の二人の状況をまとめるね。" });

            await memory.SaveConversationAsync((_, _) => Task.FromResult(response), CancellationToken.None);

            Assert.False(File.Exists(Path.Combine(directory, "summaries.jsonl")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DisabledMemoryDoesNotCreateFilesOrAlterLegacyBehavior()
    {
        var directory = CreateDirectory();
        try
        {
            var memory = PersonalityMemory.Load(directory, enabled: false);
            const string response = "<unknown>legacy response</unknown>";

            Assert.False(memory.IsEnabled);
            Assert.Null(memory.StyleCaption);
            Assert.Equal(response, memory.FilterResponse(response, out var tags));
            Assert.Empty(tags);
            Assert.Empty(Directory.GetFiles(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "karena-memory-test-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        return directory;
    }
}

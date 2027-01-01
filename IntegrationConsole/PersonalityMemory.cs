using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;

namespace IntegrationConsole;

public sealed class PersonalityMemory
{
    private const string DefaultPersona =
        "あなたはデスクトップに住むカレナ。音声で聞きやすい自然な日本語で、短く1〜3文で答えて。\n" +
        "Irodoriの話し方タグは文頭、区切りの音タグは自然な間だけ、ささやきタグは範囲を明示して使う。タグは英語、せりふは日本語。短い返事にタグを詰め込まない。";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private readonly string _directory;
    private readonly int _summaryCount;
    private readonly Action<string> _log;
    private readonly Dictionary<string, int> _tagStrengths;
    private readonly List<HumidityLevel> _humidityLevels;
    private readonly List<MemorySummary> _summaries;
    private readonly string _persona;
    private RelationshipState _state;
    private readonly bool _sceneEnabled;
    private int _sceneStrength;
    private int _contextStrength;
    private bool _estimatingScene;
    private string[] _currentResponseTags = [];

    public bool IsEnabled { get; }
    public string CurrentHumidityLevel => CurrentHumidity.Name;
    public int CurrentHumidityIndex => _humidityLevels.IndexOf(CurrentHumidity);
    public int CurrentHumidityStrength => CurrentHumidity.MaximumTagStrength;
    public int CurrentSceneStrength => _sceneStrength;
    public IReadOnlyCollection<string> CurrentResponseTags => Volatile.Read(ref _currentResponseTags);
    public string? StyleCaption => IsEnabled ? CurrentHumidity.StyleCaption : null;
    public string SystemPrompt => (IsEnabled ? BuildSystemPrompt() : DefaultPersona) +
        "\n" + ConversationOutputInstruction;
    public RelationshipState State => _state;
    public string DirectoryPath => _directory;
    private const string ConversationOutputInstruction =
        "応答は必ず「【地の文】背景や状況描写【会話】カレナが実際に話す言葉」の順で出力してください。" +
        "各見出しは一度だけ使い、地の文と会話を混ぜず、見出し以外の前置きは付けないでください。" +
        "地の文は短く、会話部は音声で自然な日本語にしてください。話し方タグは会話部だけに付けてください。";

    private PersonalityMemory(string directory, int summaryCount, Action<string> log, bool enabled,
        string persona, RelationshipState state, HumidityConfiguration humidity, List<MemorySummary> summaries,
        bool sceneEnabled)
    {
        _directory = directory;
        _summaryCount = summaryCount;
        _log = log;
        IsEnabled = enabled;
        _persona = persona;
        _state = state;
        _tagStrengths = humidity.TagStrengths;
        _humidityLevels = humidity.Levels.OrderBy(level => level.MinimumIntimacy).ToList();
        _summaries = summaries;
        _sceneEnabled = sceneEnabled;
    }

    public static PersonalityMemory Load(string directory, int summaryCount = 3, Action<string>? log = null,
        bool enabled = true, bool sceneEnabled = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (summaryCount is < 0 or > 20)
            throw new ArgumentOutOfRangeException(nameof(summaryCount));
        var writeLog = log ?? (_ => { });
        if (!enabled)
            return new PersonalityMemory(directory, summaryCount, writeLog, false, DefaultPersona,
                RelationshipState.Default, HumidityConfiguration.Default, [], sceneEnabled);

        Directory.CreateDirectory(directory);
        var persona = ReadText(Path.Combine(directory, "personality.txt"), DefaultPersona, writeLog,
            "Default personality created.");
        var state = ReadJson(Path.Combine(directory, "state.json"), RelationshipState.Default,
            writeLog, "Default relationship state created.");
        state = NormalizeState(state);
        var humidity = ReadJson(Path.Combine(directory, "humidity.json"), HumidityConfiguration.Default,
            writeLog, "Default humidity configuration created.");
        humidity = NormalizeHumidity(humidity);
        var summaries = ReadSummaries(Path.Combine(directory, "summaries.jsonl"), writeLog);
        return new PersonalityMemory(directory, summaryCount, writeLog, true, persona, state, humidity, summaries,
            sceneEnabled);
    }

    public static PersonalityMemory FromEnvironment(Func<string, string?> get, Action<string>? log = null)
    {
        var enabled = !string.Equals(get("INTEGRATION_MEMORY"), "0", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(get("INTEGRATION_MEMORY"), "false", StringComparison.OrdinalIgnoreCase);
        var directory = get("INTEGRATION_MEMORY_DIR") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "karena-desktop", "memory");
        var countText = get("INTEGRATION_MEMORY_SUMMARY_COUNT");
        if (countText is not null &&
            (!int.TryParse(countText, out var parsedCount) || parsedCount is < 0 or > 20))
            throw new ArgumentException("INTEGRATION_MEMORY_SUMMARY_COUNT must be an integer between 0 and 20.");
        var summaryCount = countText is null ? 3 : int.Parse(countText);
        var sceneSetting = get("INTEGRATION_HUMIDITY_SCENE");
        var sceneEnabled = !string.Equals(sceneSetting, "0", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(sceneSetting, "false", StringComparison.OrdinalIgnoreCase);
        return Load(directory, summaryCount, log, enabled, sceneEnabled);
    }

    public string FilterResponse(string text, out IReadOnlyList<string> usedTags)
    {
        if (!IsEnabled)
        {
            usedTags = [];
            return text;
        }
        var filter = CreateTagFilter();
        var filtered = filter.Append(text) + filter.Complete();
        usedTags = filter.UsedTags;
        return filtered;
    }

    public ResponseTagFilter CreateTagFilter() => new(_tagStrengths, GetMaximumTagStrength, ObserveTag);

    public void BeginHumidityTurn(string? utterance, string? recentUser = null, string? recentResponse = null)
    {
        Volatile.Write(ref _currentResponseTags, []);
        _contextStrength = 0;
        _sceneStrength = 0;
        _estimatingScene = IsEnabled && _sceneEnabled && !string.IsNullOrWhiteSpace(utterance);
        if (_estimatingScene)
        {
            _contextStrength = ContextStrength(utterance!);
            if (Regex.IsMatch(utterance!, @"^\s*(?:もっと|続けて|そのまま|もう一度)[、。！？!?…\s]*$", RegexOptions.CultureInvariant))
            {
                _contextStrength = Math.Max(_contextStrength, ContextStrength(recentUser ?? ""));
                foreach (var tag in _tagStrengths)
                    if (recentResponse?.Contains(tag.Key, StringComparison.Ordinal) == true)
                        _contextStrength = Math.Max(_contextStrength, tag.Value);
            }
            UpdateScene(_contextStrength);
        }
        LogHumidity(string.IsNullOrWhiteSpace(utterance) && _sceneEnabled ? "fallback" : "baseline");
    }

    private static int ContextStrength(string text)
    {
        if (Regex.IsMatch(text, @"(?:キスして|口づけして)", RegexOptions.CultureInvariant)) return 3;
        if (Regex.IsMatch(text, @"(?:抱きしめて|抱きしめたい|ぎゅっとして|くっつきたい)", RegexOptions.CultureInvariant)) return 2;
        if (Regex.IsMatch(text, @"(?:甘えたい|甘えて|そばにいて|手をつなぎたい|手をつないで)", RegexOptions.CultureInvariant)) return 1;
        return 0;
    }

    private void ObserveTag(string tag, int strength)
    {
        if (_estimatingScene && strength > 0 && strength <= _contextStrength + 1)
        {
            var previous = _sceneStrength;
            UpdateScene(Math.Max(_contextStrength, strength));
            if (_sceneStrength != previous)
                LogHumidity("scene");
        }
        if (strength <= GetMaximumTagStrength())
            Volatile.Write(ref _currentResponseTags,
                [.. Volatile.Read(ref _currentResponseTags).Append(tag).Distinct(StringComparer.Ordinal)]);
    }

    private void UpdateScene(int strength)
    {
        var stage = Array.IndexOf(RelationshipStages, _state.ExperienceStage);
        _sceneStrength = Math.Max(_sceneStrength,
            Math.Min(strength, Math.Clamp(stage + 1, 1, 3)));
    }

    private void LogHumidity(string reason)
    {
        if (!IsEnabled)
            return;
        var baseline = BaselineHumidity;
        if (reason != "fallback")
            reason = CurrentHumidity != baseline ? "scene" : "baseline";
        _log($"Humidity {CurrentHumidity.Name}: {reason}; scene strength {_sceneStrength}; baseline {baseline.Name}.");
    }

    public async Task SaveConversationAsync(
        Func<string, CancellationToken, Task<string>> summarize, CancellationToken cancellationToken)
    {
        if (!IsEnabled)
            return;
        try
        {
            var json = await summarize(BuildSummaryRequest(), cancellationToken);
            using var document = ParseSummaryDocument(json);
            var root = document.RootElement;
            var summary = ReadBoundedString(root, "summary", 4000);
            if (summary is not null)
                summary = SummaryText.Clean(summary);
            if (string.IsNullOrWhiteSpace(summary))
                throw new InvalidDataException("Summary response did not contain usable text.");
            var nextState = ReadStateUpdate(root, _state);
            var entry = new MemorySummary(DateTimeOffset.Now, summary.Trim());
            await File.AppendAllTextAsync(Path.Combine(_directory, "summaries.jsonl"),
                JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine, Encoding.UTF8, cancellationToken);
            if (!StateEquals(nextState, _state))
            {
                var previous = _state;
                await WriteJsonAsync(Path.Combine(_directory, "state.json"), nextState, cancellationToken);
                _state = nextState;
                _log($"Relationship state updated: {JsonSerializer.Serialize(previous, JsonOptions)} -> " +
                    $"{JsonSerializer.Serialize(nextState, JsonOptions)}.");
            }
            _summaries.Add(entry);
            _log($"Conversation summary saved ({entry.CreatedAt:yyyy-MM-dd}); humidity {CurrentHumidityLevel}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _log("Conversation summary generation timed out or was cancelled.");
        }
        catch (Exception exception)
        {
            _log($"Conversation summary failed ({exception.GetType().Name}); conversation remains available.");
        }
    }

    public async Task ResetAsync(CancellationToken cancellationToken)
    {
        if (IsEnabled)
        {
            var backup = Path.Combine(_directory, "backups",
                DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss-fffffff") + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(backup);
            var statePath = Path.Combine(_directory, "state.json");
            var summariesPath = Path.Combine(_directory, "summaries.jsonl");
            foreach (var path in new[] { statePath, summariesPath })
                if (File.Exists(path))
                    File.Copy(path, Path.Combine(backup, Path.GetFileName(path)));

            try
            {
                await WriteJsonAsync(statePath, RelationshipState.Default, cancellationToken);
                File.Delete(summariesPath);
            }
            catch
            {
                foreach (var path in new[] { statePath, summariesPath })
                {
                    var saved = Path.Combine(backup, Path.GetFileName(path));
                    if (File.Exists(saved))
                        File.Copy(saved, path, overwrite: true);
                    else
                        File.Delete(path);
                }
                throw;
            }
            _log($"Memory reset; backup: {backup}");
        }

        _state = RelationshipState.Default;
        _summaries.Clear();
        Volatile.Write(ref _currentResponseTags, []);
        _sceneStrength = 0;
        _contextStrength = 0;
        _estimatingScene = false;
    }

    private string BuildSystemPrompt()
    {
        var builder = new StringBuilder(_persona);
        builder.AppendLine().Append("使用可能なタグ: ")
            .Append(string.Join(" ", _tagStrengths.Keys)).Append("。")
            .Append("現在の湿度レベル: ").Append(CurrentHumidityLevel)
            .Append("（タグ強度上限 ").Append(CurrentHumidity.MaximumTagStrength).Append("）。");
        builder.AppendLine().Append("現在の状態: ")
            .Append(JsonSerializer.Serialize(_state, JsonOptions));
        var recent = _summaries.TakeLast(_summaryCount).ToArray();
        if (recent.Length > 0)
        {
            builder.AppendLine().AppendLine("最近の長期記憶:");
            foreach (var summary in recent)
                builder.Append("- ").Append(summary.CreatedAt.ToString("yyyy-MM-dd"))
                    .Append(": ").AppendLine(summary.Text);
        }
        return builder.ToString();
    }

    private string BuildSummaryRequest() =>
        "これまでの会話を日本語で短く要約し、逐語録ではなく事実・約束・感情や関係性の変化を記録してください。" +
        "summaryには" + SummaryText.OutputInstruction +
        "JSONのみで {\"summary\":\"...\",\"state\":{\"intimacy\":数値,\"experienceStage\":\"new|familiar|close|bonded\"," +
        "\"likes\":[\"...\"],\"dislikes\":[\"...\"],\"shynessInterestBalance\":数値,\"notes\":\"...\"}} を返してください。" +
        "親密度と恥ずかしさ・興味の値は現在値から上下それぞれ最大1だけ変えてください。経験段階は一度に一段階までです。" +
        "根拠がなければ現在値を維持してください。";

    private int GetMaximumTagStrength() => CurrentHumidity.MaximumTagStrength;

    private HumidityLevel BaselineHumidity =>
        _humidityLevels.LastOrDefault(item => item.MinimumIntimacy <= _state.Intimacy) ?? _humidityLevels[0];

    private HumidityLevel CurrentHumidity => _humidityLevels[Math.Max(
        _humidityLevels.IndexOf(BaselineHumidity), Math.Min(_sceneStrength, _humidityLevels.Count - 1))];

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        var temporaryPath = path + ".tmp";
        await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(value, JsonOptions),
            Encoding.UTF8, cancellationToken);
        File.Move(temporaryPath, path, overwrite: true);
    }

    private static string ReadText(string path, string defaultValue, Action<string> log, string createdMessage)
    {
        if (File.Exists(path))
            return File.ReadAllText(path, Encoding.UTF8);
        File.WriteAllText(path, defaultValue + Environment.NewLine, new UTF8Encoding(false));
        log(createdMessage);
        return defaultValue;
    }

    private static T ReadJson<T>(string path, T defaultValue, Action<string> log, string createdMessage)
    {
        if (File.Exists(path))
        {
            try
            {
                return JsonSerializer.Deserialize<T>(File.ReadAllText(path, Encoding.UTF8), JsonOptions)
                    ?? defaultValue;
            }
            catch (Exception exception) when (exception is JsonException or IOException)
            {
                log($"Could not load {Path.GetFileName(path)} ({exception.GetType().Name}); using defaults.");
                return defaultValue;
            }
        }
        File.WriteAllText(path, JsonSerializer.Serialize(defaultValue, JsonOptions) + Environment.NewLine,
            new UTF8Encoding(false));
        log(createdMessage);
        return defaultValue;
    }

    private static List<MemorySummary> ReadSummaries(string path, Action<string> log)
    {
        if (!File.Exists(path))
            return [];
        var summaries = new List<MemorySummary>();
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<MemorySummary>(line, JsonOptions);
                if (entry is { Text.Length: > 0 } && entry.Text.Length <= 4000)
                    summaries.Add(entry);
            }
            catch (JsonException)
            {
                log("A malformed summary entry was ignored.");
            }
        }
        return summaries;
    }

    private static RelationshipState NormalizeState(RelationshipState state) => new(
        Math.Clamp(state.Intimacy, 0, 100),
        state.ExperienceStage is "new" or "familiar" or "close" or "bonded"
            ? state.ExperienceStage : "new",
        NormalizeList(state.Likes),
        NormalizeList(state.Dislikes),
        Math.Clamp(state.ShynessInterestBalance, 0, 100),
        Bound(state.Notes, 2000));

    private static HumidityConfiguration NormalizeHumidity(HumidityConfiguration humidity)
    {
        var levels = humidity.Levels?
            .Where(level => level is not null && !string.IsNullOrWhiteSpace(level.Name) &&
                !string.IsNullOrWhiteSpace(level.StyleCaption) &&
                level.Name.Length <= 40 && level.StyleCaption.Length <= 4096 &&
                level.MinimumIntimacy is >= 0 and <= 100 &&
                level.MaximumTagStrength is >= 0 and <= 3)
            .OrderBy(level => level.MinimumIntimacy).ToList();
        if (levels is not { Count: > 0 })
            return HumidityConfiguration.Default;
        var tags = humidity.TagStrengths?
            .Where(entry => entry.Key.Length <= 80 && entry.Value is >= 0 and <= 3 &&
                Regex.IsMatch(entry.Key, @"^(?:<[/A-Za-z][A-Za-z0-9_/-]*>|\[[A-Za-z][A-Za-z0-9_/-]*\])$",
                    RegexOptions.CultureInvariant))
            .Take(100).ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        return new HumidityConfiguration(levels, tags is { Count: > 0 }
            ? tags : HumidityConfiguration.Default.TagStrengths);
    }

    private static RelationshipState ReadStateUpdate(JsonElement root, RelationshipState previous)
    {
        var state = root.TryGetProperty("state", out var stateElement) &&
            stateElement.ValueKind == JsonValueKind.Object ? stateElement : default;
        if (state.ValueKind == JsonValueKind.Undefined)
            return previous;
        var stage = ReadBoundedString(state, "experienceStage", 20) ?? previous.ExperienceStage;
        var previousStage = Array.IndexOf(RelationshipStages, previous.ExperienceStage);
        var nextStage = Array.IndexOf(RelationshipStages, stage);
        if (nextStage < previousStage - 1 || nextStage > previousStage + 1)
            stage = previous.ExperienceStage;
        var intimacy = ReadInteger(state, "intimacy", previous.Intimacy);
        var balance = ReadInteger(state, "shynessInterestBalance", previous.ShynessInterestBalance);
        return NormalizeState(new RelationshipState(
            Math.Clamp(intimacy, previous.Intimacy - 1, previous.Intimacy + 1),
            stage,
            MergeList(previous.Likes, ReadStringList(state, "likes")),
            MergeList(previous.Dislikes, ReadStringList(state, "dislikes")),
            Math.Clamp(balance, previous.ShynessInterestBalance - 1, previous.ShynessInterestBalance + 1),
            ReadBoundedString(state, "notes", 2000) ?? previous.Notes));
    }

    private static string[] RelationshipStages { get; } = ["new", "familiar", "close", "bonded"];

    private static bool StateEquals(RelationshipState left, RelationshipState right) =>
        left.Intimacy == right.Intimacy &&
        left.ExperienceStage == right.ExperienceStage &&
        left.Likes.SequenceEqual(right.Likes, StringComparer.Ordinal) &&
        left.Dislikes.SequenceEqual(right.Dislikes, StringComparer.Ordinal) &&
        left.ShynessInterestBalance == right.ShynessInterestBalance &&
        left.Notes == right.Notes;

    private static JsonDocument ParseSummaryDocument(string response)
    {
        try
        {
            return JsonDocument.Parse(response);
        }
        catch (JsonException)
        {
            var start = response.IndexOf('{');
            if (start < 0)
                throw;
            var depth = 0;
            var inString = false;
            var escaped = false;
            for (var index = start; index < response.Length; index++)
            {
                var character = response[index];
                if (inString)
                {
                    if (escaped)
                        escaped = false;
                    else if (character == '\\')
                        escaped = true;
                    else if (character == '"')
                        inString = false;
                    continue;
                }
                if (character == '"')
                    inString = true;
                else if (character == '{')
                    depth++;
                else if (character == '}' && --depth == 0)
                    return JsonDocument.Parse(response[start..(index + 1)]);
            }
            throw new JsonException("Summary response did not contain a complete JSON object.");
        }
    }

    private static string? ReadBoundedString(JsonElement element, string property, int maximumLength)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var text = value.GetString();
        return text is not null && text.Length <= maximumLength ? text : null;
    }

    private static int ReadInteger(JsonElement element, string property, int fallback) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt32(out var result) ? result : fallback;

    private static List<string> ReadStringList(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
            return [];
        return value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? "").Where(item => item.Length <= 200)
            .Take(10).ToList();
    }

    private static List<string> MergeList(List<string> current, List<string> suggestions) =>
        current.Concat(suggestions).Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.Ordinal).Take(20).ToList();

    private static List<string> NormalizeList(List<string>? items) =>
        (items ?? []).Where(item => !string.IsNullOrWhiteSpace(item) && item.Length <= 200)
            .Distinct(StringComparer.Ordinal).Take(20).ToList();

    private static string Bound(string? value, int length) =>
        value is null ? "" : value[..Math.Min(value.Length, length)];

    public sealed record RelationshipState(int Intimacy, string ExperienceStage,
        List<string> Likes, List<string> Dislikes, int ShynessInterestBalance, string Notes)
    {
        public static RelationshipState Default { get; } = new(0, "new", [], [], 50, "");
    }

    public sealed record MemorySummary(DateTimeOffset CreatedAt, string Text);

    public sealed record HumidityConfiguration(List<HumidityLevel> Levels, Dictionary<string, int> TagStrengths)
    {
        public static HumidityConfiguration Default { get; } = new(
        [
            new("normal", 0, "自然に話す。", 0),
            new("shy", 2, "控えめで柔らかく話す。", 1),
            new("warm", 4, "温かみのある柔らかい声で話す。", 2),
            new("maximum", 8, "落ち着いた、より親しみのある声で話す。", 3)
        ],
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["<bright>"] = 0, ["<soft>"] = 1, ["<shy>"] = 1, ["<whisper>"] = 2,
            ["</whisper>"] = 2, ["<breath>"] = 2, ["<sigh>"] = 2, ["<breathy>"] = 2,
            ["<trembling>"] = 2, ["<flustered>"] = 3, ["<moan>"] = 3, ["<panting>"] = 3
        });
    }

    public sealed record HumidityLevel(string Name, int MinimumIntimacy, string StyleCaption,
        int MaximumTagStrength);
}

public sealed class ResponseTagFilter
{
    private readonly IReadOnlyDictionary<string, int> _allowedTags;
    private readonly Func<int> _maximumStrength;
    private readonly Action<string, int> _observeTag;
    private readonly List<string> _usedTags = [];
    private readonly StringBuilder _candidate = new();
    private char _closing;
    private char _opening;

    internal ResponseTagFilter(IReadOnlyDictionary<string, int> allowedTags, Func<int> maximumStrength,
        Action<string, int> observeTag)
    {
        _allowedTags = allowedTags;
        _maximumStrength = maximumStrength;
        _observeTag = observeTag;
    }

    public IReadOnlyList<string> UsedTags => _usedTags;

    public string Append(string text)
    {
        var output = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (_candidate.Length > 0)
            {
                if (_candidate.Length == 1 && !IsTagStart(character, _opening))
                {
                    output.Append(_candidate).Append(character);
                    ClearCandidate();
                    continue;
                }
                _candidate.Append(character);
                if (_candidate.Length > 80)
                {
                    output.Append(_candidate);
                    ClearCandidate();
                }
                else if (character == _closing)
                {
                    var tag = _candidate.ToString();
                    if (_allowedTags.TryGetValue(tag, out var strength))
                    {
                        _observeTag(tag, strength);
                        if (strength <= _maximumStrength())
                        {
                            output.Append(tag);
                            _usedTags.Add(tag);
                        }
                    }
                    ClearCandidate();
                }
                continue;
            }
            if (character is '<' or '[')
            {
                _candidate.Append(character);
                _closing = character == '<' ? '>' : ']';
                _opening = character;
            }
            else
                output.Append(character);
        }
        return output.ToString();
    }

    public string Complete()
    {
        var remainder = _candidate.ToString();
        _candidate.Clear();
        _closing = '\0';
        _opening = '\0';
        return remainder;
    }

    private static bool IsTagStart(char character, char opening) =>
        opening == '<'
            ? character == '/' || character is >= 'A' and <= 'Z' or >= 'a' and <= 'z'
            : character is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    private void ClearCandidate()
    {
        _candidate.Clear();
        _closing = '\0';
        _opening = '\0';
    }
}

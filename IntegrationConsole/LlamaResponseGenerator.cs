using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bridge;
using MouthSpike;

namespace IntegrationConsole;

public sealed class LlamaResponseGenerator : IConversationStreamingResponseGenerator, IMemoryResettable, IDisposable
{
    private const int ContextSize = 8192;
    private const int MaxResponseTokens = 256;
    private const int TokenMargin = 32;
    private const int DefaultHistoryCompressionThreshold = 3000;
    private const int DefaultHistoryRecentTurns = 6;
    private const string CompressedHistoryPrefix = "これまでの会話の要約：";
    private const string FallbackResponse = "ごめんね、うまく返事できなかった。もう一度話してね。";
    private const string Persona = "あなたはデスクトップに住むカレナ。太陽のように元気いっぱいでしっかり者。知識豊富でオタク文化やネットミームにも詳しく、けろのことが大好き。音声で聞きやすい自然な日本語で、短く1〜3文で答えて。\n" +
        "応答は必ず「【地の文】背景や状況描写【会話】カレナが実際に話す言葉」の順で出力してください。各見出しは一度だけ使い、見出し以外の前置きは付けず、話し方タグは会話部だけに付けてください。";
    private static readonly Regex LookRequest = new(@"(?:見て|みて)(?:[、。！？!?\s]|$|ください|くれる|ほしい|欲しい|よ|ね)", RegexOptions.CultureInvariant);
    private readonly HttpClient _client;
    private readonly string _token;
    private readonly string? _eyeToken;
    private readonly Action<string> _log;
    private readonly PersonalityMemory? _memory;
    private readonly bool _historyCompressionEnabled;
    private readonly int _historyCompressionThreshold;
    private readonly int _historyRecentTurns;
    private readonly CancellationTokenSource _compressionCancellation = new();
    public bool StreamingEnabled { get; }
    private readonly List<Message> _history = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _compressionSync = new();
    private readonly Uri _baseAddress = new("http://127.0.0.1:8080/");
    private Task? _compressionTask;
    private bool _compressionRunning;
    private bool _compressionRequested;
    private long _historyGeneration;

    public LlamaResponseGenerator(string token, string? eyeToken = null, HttpClient? client = null,
        Action<string>? log = null, bool streamingEnabled = true, PersonalityMemory? memory = null,
        bool? historyCompressionEnabled = null, int? historyCompressionThreshold = null,
        int? historyRecentTurns = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (historyCompressionThreshold is < 1 or > ContextSize)
            throw new ArgumentOutOfRangeException(nameof(historyCompressionThreshold));
        if (historyRecentTurns is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(historyRecentTurns));
        _token = token;
        _eyeToken = eyeToken;
        _log = log ?? (message => ConsoleLog.Write("response", message, ConsoleColor.Yellow));
        _memory = memory;
        StreamingEnabled = streamingEnabled;
        _historyCompressionEnabled = historyCompressionEnabled ??
            ReadBooleanEnvironment("INTEGRATION_HISTORY_COMPRESSION", true);
        _historyCompressionThreshold = historyCompressionThreshold ??
            ReadIntegerEnvironment("INTEGRATION_HISTORY_COMPRESSION_TOKENS", DefaultHistoryCompressionThreshold, 1, ContextSize);
        _historyRecentTurns = historyRecentTurns ??
            ReadIntegerEnvironment("INTEGRATION_HISTORY_RECENT_TURNS", DefaultHistoryRecentTurns, 1, 100);
        _client = client ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = TimeSpan.FromMinutes(3)
        };
    }

    public Task<Utterance> GenerateAsync(Utterance incoming, CancellationToken cancellationToken) =>
        GenerateConversationAsync(incoming, (_, _) => Task.CompletedTask, cancellationToken);

    public async Task<Utterance> GenerateConversationAsync(Utterance incoming,
        Func<string, CancellationToken, Task> onNarration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onNarration);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var user = new Message("user", incoming.Text);
            BeginHumidityTurn(incoming.Text);
            var image = LookRequest.IsMatch(incoming.Text) ? await CaptureAsync(cancellationToken) : null;
            var retained = new List<Message>(_history);
            object[] requestMessages;
            while (true)
            {
                List<Message> messages = [new Message("system", SystemPrompt), .. retained, user];
                requestMessages = messages.Select(m => (object)new { role = m.Role, content = (object)m.Content }).ToArray();
                if (image is not null)
                    requestMessages[^1] = new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = incoming.Text },
                            new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(image) } }
                        }
                    };
                var tokens = await CountTokensAsync(requestMessages, cancellationToken);
                if (tokens < 0)
                    throw new InvalidDataException("The LLM returned an invalid token count.");
                if (tokens <= ContextSize - MaxResponseTokens - TokenMargin)
                    break;
                if (retained.Count == 0)
                    throw new InvalidDataException("The utterance exceeds the context budget.");
                RemoveOldestHistoryUnit(retained);
            }

            string? text = null;
            string? historyText = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (attempt > 0)
                    BeginHumidityTurn(incoming.Text);
                using var request = CreateRequest("v1/chat/completions", new
                {
                    model = "local-model",
                    messages = requestMessages,
                    temperature = 0.7,
                    top_p = 0.9,
                    repeat_penalty = 1.05,
                    max_tokens = MaxResponseTokens,
                    stream = false,
                    reasoning_effort = "none",
                    chat_template_kwargs = new { enable_thinking = false }
                });
                HttpResponseMessage response;
                try
                {
                    response = await _client.SendAsync(request, cancellationToken);
                }
                catch (HttpRequestException) when (attempt > 0)
                {
                    _log("Response retry failed (HttpRequestException); using fallback.");
                    break;
                }
                using (response)
                {
                    if (attempt > 0 && !response.IsSuccessStatusCode)
                    {
                        _log("Response retry failed (HTTP error); using fallback.");
                        break;
                    }
                    response.EnsureSuccessStatusCode();
                    var format = "root=invalid-json";
                    var retry = false;
                    try
                    {
                        using var json = await ReadChatResponseAsync(response, cancellationToken);
                        historyText = Sanitize(ParseResponse(json.RootElement, out format, out retry));
                        var parsed = ConversationResponseParser.Parse(historyText);
                        text = parsed.Dialogue;
                        if (!string.IsNullOrWhiteSpace(parsed.Narration))
                            await onNarration(parsed.Narration, cancellationToken);
                        if (string.IsNullOrWhiteSpace(text))
                            throw new InvalidDataException("The LLM returned no usable response content.");
                        break;
                    }
                    catch (InvalidDataException exception)
                    {
                        var message = format == "root=invalid-json"
                            ? "The LLM returned invalid JSON." : "The LLM returned no usable response content.";
                        LogInvalidData(exception, message, format);
                        if (!retry) break;
                    }
                }
            }

            if (text is null)
            {
                _memory?.BeginHumidityTurn(null);
                return new Utterance { Id = incoming.Id, Timestamp = DateTimeOffset.UtcNow, Direction = "mouth", Text = FallbackResponse };
            }

            _history.Clear();
            _history.AddRange(retained);
            _history.Add(user);
            _history.Add(new Message("assistant", historyText ?? text));
            ScheduleHistoryCompression();
            return new Utterance { Id = incoming.Id, Timestamp = DateTimeOffset.UtcNow, Direction = "mouth", Text = text };
        }
        catch (InvalidDataException exception)
        {
            var message = exception.Message switch
            {
                "The LLM returned an invalid token count." => "The LLM returned an invalid token count.",
                "The utterance exceeds the context budget." => "The utterance exceeds the context budget.",
                "Eye capture returned an invalid image." => "Eye capture returned an invalid image.",
                _ => "Invalid data (details suppressed)."
            };
            LogInvalidData(exception, message, "not-a-chat-response");
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<StreamingGenerationResult> GenerateStreamingAsync(
        Utterance incoming, Func<string, CancellationToken, Task> onSentence, CancellationToken cancellationToken)
        => await GenerateConversationStreamingAsync(incoming, (_, _) => Task.CompletedTask, onSentence,
            cancellationToken);

    public async Task<StreamingGenerationResult> GenerateConversationStreamingAsync(
        Utterance incoming, Func<string, CancellationToken, Task> onNarration,
        Func<string, CancellationToken, Task> onSentence, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onNarration);
        ArgumentNullException.ThrowIfNull(onSentence);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var user = new Message("user", incoming.Text);
            BeginHumidityTurn(incoming.Text);
            var image = LookRequest.IsMatch(incoming.Text) ? await CaptureAsync(cancellationToken) : null;
            var retained = new List<Message>(_history);
            var requestMessages = await PrepareMessagesAsync(incoming, user, image, retained, cancellationToken);
            var timer = Stopwatch.StartNew();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (attempt > 0)
                    BeginHumidityTurn(incoming.Text);
                var tagFilter = _memory?.IsEnabled == true ? _memory.CreateTagFilter() : null;
                var generated = new StringBuilder();
                var dialogueBuffer = new StreamingSentenceBuffer();
                var narrationBuffer = "";
                var dialogueFragments = new StringBuilder();
                var responseParser = new ConversationResponseParser(
                    narration => narrationBuffer = narration,
                    dialogue => dialogueFragments.Append(dialogue));
                var emittedDialogueLength = 0;
                var emittedNarration = false;
                double? firstTokenMilliseconds = null;
                double? firstSentenceMilliseconds = null;
                try
                {
                    using var request = CreateRequest("v1/chat/completions", new
                    {
                        model = "local-model",
                        messages = requestMessages,
                        temperature = 0.7,
                        top_p = 0.9,
                        repeat_penalty = 1.05,
                        max_tokens = MaxResponseTokens,
                        stream = true,
                        reasoning_effort = "none",
                        chat_template_kwargs = new { enable_thinking = false }
                    });
                    using var response = await _client.SendAsync(request,
                        HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    response.EnsureSuccessStatusCode();
                    await ReadStreamingResponseAsync(response, async content =>
                    {
                        if (content.Length == 0)
                            return;
                        if (tagFilter is not null)
                            content = tagFilter.Append(content);
                        if (content.Length == 0)
                            return;
                        firstTokenMilliseconds ??= timer.Elapsed.TotalMilliseconds;
                        generated.Append(content);
                        responseParser.Append(content);
                        if (!emittedNarration && narrationBuffer.Length > 0)
                        {
                            emittedNarration = true;
                            await onNarration(narrationBuffer, cancellationToken);
                        }
                        var dialogueDelta = dialogueFragments.ToString(emittedDialogueLength,
                            dialogueFragments.Length - emittedDialogueLength);
                        emittedDialogueLength = dialogueFragments.Length;
                        foreach (var sentence in dialogueBuffer.Append(dialogueDelta))
                        {
                            firstSentenceMilliseconds ??= timer.Elapsed.TotalMilliseconds;
                            await onSentence(sentence, cancellationToken);
                        }
                    }, cancellationToken);

                    if (tagFilter is not null)
                    {
                        var trailing = tagFilter.Complete();
                        generated.Append(trailing);
                        if (trailing.Length > 0)
                        {
                            responseParser.Append(trailing);
                            if (!emittedNarration && narrationBuffer.Length > 0)
                            {
                                emittedNarration = true;
                                await onNarration(narrationBuffer, cancellationToken);
                            }
                            var dialogueDelta = dialogueFragments.ToString(emittedDialogueLength,
                                dialogueFragments.Length - emittedDialogueLength);
                            emittedDialogueLength = dialogueFragments.Length;
                            foreach (var sentence in dialogueBuffer.Append(dialogueDelta))
                            {
                                firstSentenceMilliseconds ??= timer.Elapsed.TotalMilliseconds;
                                await onSentence(sentence, cancellationToken);
                            }
                        }
                    }
                    var parsed = responseParser.Complete();
                    if (!emittedNarration && parsed.Narration.Length > 0)
                        await onNarration(parsed.Narration, cancellationToken);
                    var finalDialogueDelta = dialogueFragments.ToString(emittedDialogueLength,
                        dialogueFragments.Length - emittedDialogueLength);
                    foreach (var sentence in dialogueBuffer.Append(finalDialogueDelta))
                    {
                        firstSentenceMilliseconds ??= timer.Elapsed.TotalMilliseconds;
                        await onSentence(sentence, cancellationToken);
                    }
                    var remainder = dialogueBuffer.Complete();
                    if (remainder is not null)
                    {
                        firstSentenceMilliseconds ??= timer.Elapsed.TotalMilliseconds;
                        await onSentence(remainder, cancellationToken);
                    }
                    if (string.IsNullOrWhiteSpace(generated.ToString()) ||
                        !SentenceSplitter.ContainsSpeakableText(parsed.Dialogue))
                    {
                        generated.Clear();
                        throw new InvalidDataException("The LLM returned no usable response content.");
                    }

                    var responseUtterance = CreateResponse(incoming, parsed.Dialogue);
                    SaveHistory(retained, user, generated.ToString());
                    LogUsedTags(tagFilter?.UsedTags ?? []);
                    timer.Stop();
                    return new StreamingGenerationResult(responseUtterance,
                        firstTokenMilliseconds ?? timer.Elapsed.TotalMilliseconds,
                        firstSentenceMilliseconds ?? timer.Elapsed.TotalMilliseconds,
                        timer.Elapsed.TotalMilliseconds);
                }
                catch (Exception exception) when (generated.Length > 0)
                {
                    if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                        throw;
                    SaveHistory(retained, user, generated.ToString());
                    try
                    {
                        var partial = responseParser.Complete();
                        if (!emittedNarration && partial.Narration.Length > 0)
                            await onNarration(partial.Narration, cancellationToken);
                        var partialDialogueDelta = dialogueFragments.ToString(emittedDialogueLength,
                            dialogueFragments.Length - emittedDialogueLength);
                        foreach (var sentence in dialogueBuffer.Append(partialDialogueDelta))
                            await onSentence(sentence, cancellationToken);
                        var partialRemainder = dialogueBuffer.Complete();
                        if (partialRemainder is not null)
                            await onSentence(partialRemainder, cancellationToken);
                    }
                    catch (Exception flushException)
                    {
                        _log($"Partial response flush failed ({flushException.GetType().Name}).");
                    }
                    throw new StreamingGenerationException(
                        "Streaming response failed after partial output.", generated.ToString(), exception);
                }
                catch (InvalidDataException exception)
                {
                    LogInvalidData(exception, "The LLM returned no usable response content.",
                        "streaming response has no usable content");
                    if (attempt == 0)
                        continue;
                }
            }

            var fallback = CreateResponse(incoming, FallbackResponse);
            _memory?.BeginHumidityTurn(null);
            await onSentence(FallbackResponse, cancellationToken);
            timer.Stop();
            return new StreamingGenerationResult(fallback, timer.Elapsed.TotalMilliseconds,
                timer.Elapsed.TotalMilliseconds, timer.Elapsed.TotalMilliseconds);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<object[]> PrepareMessagesAsync(Utterance incoming, Message user, byte[]? image,
        List<Message> retained, CancellationToken cancellationToken)
    {
        while (true)
        {
            List<Message> messages = [new Message("system", SystemPrompt), .. retained, user];
            object[] requestMessages = messages.Select(m => (object)new { role = m.Role, content = (object)m.Content }).ToArray();
            if (image is not null)
                requestMessages[^1] = new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = incoming.Text },
                        new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(image) } }
                    }
                };
            var tokens = await CountTokensAsync(requestMessages, cancellationToken);
            if (tokens < 0)
                throw new InvalidDataException("The LLM returned an invalid token count.");
            if (tokens <= ContextSize - MaxResponseTokens - TokenMargin)
                return requestMessages;
            if (retained.Count == 0)
                throw new InvalidDataException("The utterance exceeds the context budget.");
            RemoveOldestHistoryUnit(retained);
        }
    }

    private void SaveHistory(List<Message> retained, Message user, string text)
    {
        _history.Clear();
        _history.AddRange(retained);
        _history.Add(user);
        _history.Add(new Message("assistant", text));
        ScheduleHistoryCompression();
    }

    private void BeginHumidityTurn(string text)
    {
        var recentUser = _history.LastOrDefault(message => message.Role == "user")?.Content;
        var recentResponse = _history.LastOrDefault(message => message.Role == "assistant" &&
            !message.Content.StartsWith(CompressedHistoryPrefix, StringComparison.Ordinal))?.Content;
        _memory?.BeginHumidityTurn(text, recentUser, recentResponse);
    }

    private static Utterance CreateResponse(Utterance incoming, string text) => new()
    {
        Id = incoming.Id,
        Timestamp = DateTimeOffset.UtcNow,
        Direction = "mouth",
        Text = text
    };

    private static async Task ReadStreamingResponseAsync(HttpResponseMessage response,
        Func<string, Task> onContent, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken),
            Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.Length == 0)
            {
                await DispatchEventAsync();
                continue;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                    data.Append('\n');
                var value = line.AsSpan(5);
                if (!value.IsEmpty && value[0] == ' ')
                    value = value[1..];
                data.Append(value);
            }
        }
        await DispatchEventAsync();

        async Task DispatchEventAsync()
        {
            if (data.Length == 0)
                return;
            var payload = data.ToString();
            data.Clear();
            if (payload == "[DONE]")
                return;
            JsonDocument json;
            try
            {
                json = JsonDocument.Parse(payload);
            }
            catch (JsonException)
            {
                throw new InvalidDataException("The LLM returned invalid streaming JSON.");
            }
            using (json)
            {
                var choices = Property(json.RootElement, "choices");
                if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                    return;
                var delta = Property(choices[0], "delta");
                var content = Property(delta, "content");
                if (content.ValueKind == JsonValueKind.String)
                    await onContent(content.GetString() ?? "");
            }
        }
    }

    private async Task<int> CountTokensAsync(object[] messages, CancellationToken cancellationToken)
    {
        using var tokenizeRequest = CreateRequest("v1/chat/completions/input_tokens", new
        {
            model = "local-model", messages, reasoning_effort = "none",
            chat_template_kwargs = new { enable_thinking = false }
        });
        using var tokenizeResponse = await _client.SendAsync(tokenizeRequest, cancellationToken);
        tokenizeResponse.EnsureSuccessStatusCode();
        using var tokens = await JsonDocument.ParseAsync(await tokenizeResponse.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        return tokens.RootElement.GetProperty("input_tokens").GetInt32();
    }

    private static async Task<JsonDocument> ReadChatResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The LLM returned invalid JSON.");
        }
    }

    private static string ParseResponse(JsonElement root, out string format, out bool retry)
    {
        var choices = Property(root, "choices");
        var choice = choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 ? choices[0] : default;
        var message = Property(choice, "message");
        var content = Property(message, "content");
        var reasoning = Property(message, "reasoning_content");
        var finish = Property(choice, "finish_reason");
        var finishReason = finish.ValueKind == JsonValueKind.String ? finish.GetString() switch
        {
            "stop" => "stop", "length" => "length", "content_filter" => "content_filter",
            "tool_calls" => "tool_calls", _ => "other"
        } : Kind(finish);
        format = $"root={Kind(root)}; choices={Kind(choices)}; choice={Kind(choice)}; message={Kind(message)}; " +
            $"content={Kind(content)}; reasoning_content={Kind(reasoning)}; finish_reason={finishReason}";
        retry = message.ValueKind == JsonValueKind.Object && finishReason is not ("content_filter" or "tool_calls");
        var text = content.ValueKind == JsonValueKind.String ? content.GetString() : null;
        if (finishReason is "content_filter" or "tool_calls" || string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException("The LLM returned no usable response content.");
        return text;
    }

    public async Task CompleteConversationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await WaitForHistoryCompressionAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _log("History compression wait cancelled before conversation summary.");
            return;
        }
        if (_memory is not { IsEnabled: true } || _history.Count == 0)
            return;
        try
        {
            await _gate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _log("Conversation summary skipped because shutdown timed out.");
            return;
        }
        try
        {
            if (_history.Count == 0)
                return;
            await _memory.SaveConversationAsync(async (summaryPrompt, token) =>
            {
                var retained = new List<Message>(_history);
                var user = new Message("user", summaryPrompt);
                object[] messages;
                while (true)
                {
                    var chat = new List<Message> { new("system", SystemPrompt) };
                    chat.AddRange(retained);
                    chat.Add(user);
                    messages = chat.Select(message => (object)new
                    {
                        role = message.Role,
                        content = message.Content
                    }).ToArray();
                    var tokens = await CountTokensAsync(messages, token);
                    if (tokens < 0)
                        throw new InvalidDataException("The LLM returned an invalid token count.");
                    if (tokens <= ContextSize - 512 - TokenMargin)
                        break;
                    if (retained.Count < 2)
                        throw new InvalidDataException("The conversation exceeds the summary context budget.");
                    RemoveOldestHistoryUnit(retained);
                }

                using var request = CreateRequest("v1/chat/completions", new
                {
                    model = "local-model",
                    messages,
                    temperature = 0.2,
                    max_tokens = 512,
                    stream = false,
                    reasoning_effort = "none",
                    chat_template_kwargs = new { enable_thinking = false }
                });
                using var response = await _client.SendAsync(request, token);
                response.EnsureSuccessStatusCode();
                using var json = await ReadChatResponseAsync(response, token);
                return ParseResponse(json.RootElement, out _, out _);
            }, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ResetMemoryAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_memory is not null)
                await _memory.ResetAsync(cancellationToken);
            _history.Clear();
            _historyGeneration++;
        }
        finally
        {
            _gate.Release();
        }
    }

    private string SystemPrompt => _memory is { IsEnabled: true } ? _memory.SystemPrompt : Persona;

    private static bool ReadBooleanEnvironment(string name, bool defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return value is null ? defaultValue :
            !string.Equals(value, "0", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
    }

    private static int ReadIntegerEnvironment(string name, int defaultValue, int minimum, int maximum)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (value is null)
            return defaultValue;
        if (!int.TryParse(value, out var parsed) || parsed < minimum || parsed > maximum)
            throw new ArgumentException($"{name} must be an integer between {minimum} and {maximum}.");
        return parsed;
    }

    private void ScheduleHistoryCompression()
    {
        if (!_historyCompressionEnabled)
            return;
        lock (_compressionSync)
        {
            if (_compressionRunning)
            {
                _compressionRequested = true;
                return;
            }
            _compressionRunning = true;
            _compressionTask = RunHistoryCompressionAsync();
        }
    }

    private async Task RunHistoryCompressionAsync()
    {
        try
        {
            while (true)
            {
                lock (_compressionSync)
                    _compressionRequested = false;
                await CompressHistoryOnceAsync(_compressionCancellation.Token);
                lock (_compressionSync)
                {
                    if (_compressionRequested)
                        continue;
                    _compressionRunning = false;
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (_compressionCancellation.IsCancellationRequested)
        {
            lock (_compressionSync)
                _compressionRunning = false;
        }
    }

    private async Task CompressHistoryOnceAsync(CancellationToken cancellationToken)
    {
        long generation = -1;
        try
        {
            List<Message> snapshot;
            await _gate.WaitAsync(cancellationToken);
            try
            {
                snapshot = [.. _history];
                generation = _historyGeneration;
            }
            finally
            {
                _gate.Release();
            }

            var prefixEnd = GetRecentHistoryStart(snapshot, _historyRecentTurns);
            if (prefixEnd == 0)
                return;
            var beforeTokens = await CountHistoryTokensAsync(snapshot, cancellationToken);
            if (beforeTokens <= _historyCompressionThreshold)
                return;

            var oldMessages = snapshot.Take(prefixEnd).ToList();
            var prompt = new Message("user",
                "ここまでの会話を、事実・約束・感情や関係性の変化・進行中の話題が残るよう日本語で簡潔に要約してください。" +
                "逐語録や細かな言い換えは避け、人物像・現在の状態・この会話の前提と矛盾する内容を追加しないでください。" +
                SummaryText.OutputInstruction);
            var requestMessages = new List<object> { new { role = "system", content = SystemPrompt } };
            requestMessages.AddRange(oldMessages.Select(message =>
                (object)new { role = message.Role, content = message.Content }));
            requestMessages.Add(new { role = prompt.Role, content = prompt.Content });

            var timer = Stopwatch.StartNew();
            string summary;
            using (var request = CreateRequest("v1/chat/completions", new
            {
                model = "local-model",
                messages = requestMessages,
                temperature = 0.2,
                max_tokens = 512,
                stream = false,
                reasoning_effort = "none",
                chat_template_kwargs = new { enable_thinking = false }
            }))
            using (var response = await _client.SendAsync(request, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                using var json = await ReadChatResponseAsync(response, cancellationToken);
                summary = SummaryText.Clean(ParseResponse(json.RootElement, out _, out _));
            }
            if (string.IsNullOrWhiteSpace(summary))
                throw new InvalidDataException("The LLM returned no usable history summary.");

            var replacement = new List<Message> { new("assistant", CompressedHistoryPrefix + summary) };
            replacement.AddRange(snapshot.Skip(prefixEnd));
            var afterTokens = await CountHistoryTokensAsync(replacement, cancellationToken);

            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (generation != _historyGeneration || !HistoryStartsWith(_history, snapshot, prefixEnd))
                {
                    _log("History compression was discarded because the history changed before replacement.");
                    return;
                }

                replacement = [new Message("assistant", CompressedHistoryPrefix + summary)];
                replacement.AddRange(_history.Skip(prefixEnd));
                _history.Clear();
                _history.AddRange(replacement);
            }
            finally
            {
                _gate.Release();
            }

            timer.Stop();
            _log($"History compressed: {beforeTokens} -> {afterTokens} tokens in " +
                $"{timer.Elapsed.TotalMilliseconds:F0} ms. Summary: {summary}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _log($"History compression failed ({exception.GetType().Name}); falling back to recent raw turns.");
            await ApplyCompressionFallbackAsync(generation, cancellationToken);
        }
    }

    private async Task ApplyCompressionFallbackAsync(long generation, CancellationToken cancellationToken)
    {
        try
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (generation != _historyGeneration)
                    return;
                var start = GetRecentHistoryStart(_history, _historyRecentTurns);
                if (start > 0)
                    _history.RemoveRange(0, start);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task<int> CountHistoryTokensAsync(IReadOnlyList<Message> history,
        CancellationToken cancellationToken)
    {
        var messages = new List<object> { new { role = "system", content = SystemPrompt } };
        messages.AddRange(history.Select(message => (object)new { role = message.Role, content = message.Content }));
        var count = await CountTokensAsync(messages.ToArray(), cancellationToken);
        if (count < 0)
            throw new InvalidDataException("The LLM returned an invalid token count.");
        return count;
    }

    private static int GetRecentHistoryStart(IReadOnlyList<Message> history, int recentTurns)
    {
        var userMessages = history.Select((message, index) => (message, index))
            .Where(item => item.message.Role == "user").Select(item => item.index).ToArray();
        return userMessages.Length <= recentTurns ? 0 : userMessages[^recentTurns];
    }

    private static bool HistoryStartsWith(IReadOnlyList<Message> history, IReadOnlyList<Message> snapshot,
        int count)
    {
        if (history.Count < count)
            return false;
        for (var index = 0; index < count; index++)
            if (history[index] != snapshot[index])
                return false;
        return true;
    }

    private static void RemoveOldestHistoryUnit(List<Message> history)
    {
        var count = history.Count > 0 && history[0].Role == "assistant" &&
            history[0].Content.StartsWith(CompressedHistoryPrefix, StringComparison.Ordinal) ? 1 : 2;
        history.RemoveRange(0, Math.Min(count, history.Count));
    }

    private async Task WaitForHistoryCompressionAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task? task;
            lock (_compressionSync)
                task = _compressionTask;
            if (task is null)
                return;
            await task.WaitAsync(cancellationToken);
            lock (_compressionSync)
                if (ReferenceEquals(task, _compressionTask) && !_compressionRunning)
                    return;
        }
    }

    private string Sanitize(string text)
    {
        if (_memory?.IsEnabled != true)
            return text;
        var filtered = _memory.FilterResponse(text, out var tags);
        LogUsedTags(tags);
        return filtered;
    }

    private void LogUsedTags(IReadOnlyCollection<string> tags)
    {
        if (_memory?.IsEnabled == true && tags.Count > 0)
            _log($"Tagged response (humidity {_memory.CurrentHumidityLevel}): {string.Join(" ", tags)}");
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string Kind(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Undefined => "missing",
        JsonValueKind.String => string.IsNullOrWhiteSpace(element.GetString()) ? "empty-string" : "string",
        _ => element.ValueKind.ToString().ToLowerInvariant()
    };

    private void LogInvalidData(InvalidDataException exception, string safeMessage, string format)
    {
        var frames = new StackTrace(exception, false).GetFrames()
            .Select(frame => frame.GetMethod())
            .Where(method => method?.DeclaringType?.FullName?.StartsWith(
                typeof(LlamaResponseGenerator).FullName!, StringComparison.Ordinal) == true)
            .Select(method => $"{method!.DeclaringType!.Name}.{method.Name}");
        _log($"InvalidDataException: {safeMessage} Format: {format}. Stack: {string.Join(" <- ", frames)}");
    }

    private async Task<byte[]> CaptureAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_eyeToken))
            throw new InvalidOperationException("EYE_SPIKE_TOKEN is required for capture.");
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:9877/capture");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _eyeToken);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "image/jpeg" ||
            response.Content.Headers.ContentLength is not long length || length <= 0 || length > 10 * 1024 * 1024)
            throw new InvalidDataException("Eye capture returned an invalid image.");
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    private HttpRequestMessage CreateRequest(string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseAddress, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Content = JsonContent.Create(body);
        return request;
    }

    public void Dispose()
    {
        _client.Dispose();
        _gate.Dispose();
    }

    private sealed record Message(string Role, string Content);
}

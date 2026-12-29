using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bridge;

namespace IntegrationConsole;

public sealed class LlamaResponseGenerator : IStreamingResponseGenerator, IDisposable
{
    private const int ContextSize = 8192;
    private const int MaxResponseTokens = 256;
    private const int TokenMargin = 32;
    private const string FallbackResponse = "ごめんね、うまく返事できなかった。もう一度話してね。";
    private const string Persona = "あなたはデスクトップに住むカレナ。太陽のように元気いっぱいでしっかり者。知識豊富でオタク文化やネットミームにも詳しく、けろのことが大好き。音声で聞きやすい自然な日本語で、短く1〜3文で答えて。";
    private static readonly Regex LookRequest = new(@"(?:見て|みて)(?:[、。！？!?\s]|$|ください|くれる|ほしい|欲しい|よ|ね)", RegexOptions.CultureInvariant);
    private readonly HttpClient _client;
    private readonly string _token;
    private readonly string? _eyeToken;
    private readonly Action<string> _log;
    public bool StreamingEnabled { get; }
    private readonly List<Message> _history = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Uri _baseAddress = new("http://127.0.0.1:8080/");

    public LlamaResponseGenerator(string token, string? eyeToken = null, HttpClient? client = null,
        Action<string>? log = null, bool streamingEnabled = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        _token = token;
        _eyeToken = eyeToken;
        _log = log ?? (message => ConsoleLog.Write("response", message, ConsoleColor.Yellow));
        StreamingEnabled = streamingEnabled;
        _client = client ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = TimeSpan.FromMinutes(3)
        };
    }

    public async Task<Utterance> GenerateAsync(Utterance incoming, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var user = new Message("user", incoming.Text);
            var image = LookRequest.IsMatch(incoming.Text) ? await CaptureAsync(cancellationToken) : null;
            var retained = new List<Message>(_history);
            object[] requestMessages;
            while (true)
            {
                List<Message> messages = [new Message("system", Persona), .. retained, user];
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
                retained.RemoveRange(0, 2);
            }

            string? text = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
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
                        text = ParseResponse(json.RootElement, out format, out retry);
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
                return new Utterance { Id = incoming.Id, Timestamp = DateTimeOffset.UtcNow, Direction = "mouth", Text = FallbackResponse };

            _history.Clear();
            _history.AddRange(retained);
            _history.Add(user);
            _history.Add(new Message("assistant", text));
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
    {
        ArgumentNullException.ThrowIfNull(onSentence);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var user = new Message("user", incoming.Text);
            var image = LookRequest.IsMatch(incoming.Text) ? await CaptureAsync(cancellationToken) : null;
            var retained = new List<Message>(_history);
            var requestMessages = await PrepareMessagesAsync(incoming, user, image, retained, cancellationToken);
            var timer = Stopwatch.StartNew();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var generated = new StringBuilder();
                var sentenceBuffer = new StreamingSentenceBuffer();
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
                        firstTokenMilliseconds ??= timer.Elapsed.TotalMilliseconds;
                        generated.Append(content);
                        foreach (var sentence in sentenceBuffer.Append(content))
                        {
                            firstSentenceMilliseconds ??= timer.Elapsed.TotalMilliseconds;
                            await onSentence(sentence, cancellationToken);
                        }
                    }, cancellationToken);

                    var remainder = sentenceBuffer.Complete();
                    if (remainder is not null)
                    {
                        firstSentenceMilliseconds ??= timer.Elapsed.TotalMilliseconds;
                        await onSentence(remainder, cancellationToken);
                    }
                    if (string.IsNullOrWhiteSpace(generated.ToString()))
                        throw new InvalidDataException("The LLM returned no usable response content.");

                    var responseUtterance = CreateResponse(incoming, generated.ToString());
                    SaveHistory(retained, user, responseUtterance.Text);
                    timer.Stop();
                    return new StreamingGenerationResult(responseUtterance,
                        firstTokenMilliseconds ?? timer.Elapsed.TotalMilliseconds,
                        firstSentenceMilliseconds ?? timer.Elapsed.TotalMilliseconds,
                        timer.Elapsed.TotalMilliseconds);
                }
                catch (Exception exception) when (generated.Length > 0)
                {
                    SaveHistory(retained, user, generated.ToString());
                    if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                        throw;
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
            List<Message> messages = [new Message("system", Persona), .. retained, user];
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
            retained.RemoveRange(0, 2);
        }
    }

    private void SaveHistory(List<Message> retained, Message user, string text)
    {
        _history.Clear();
        _history.AddRange(retained);
        _history.Add(user);
        _history.Add(new Message("assistant", text));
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

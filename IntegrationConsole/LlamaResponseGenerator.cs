using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bridge;

namespace IntegrationConsole;

public sealed class LlamaResponseGenerator : IResponseGenerator, IDisposable
{
    private const int ContextSize = 8192;
    private const int MaxResponseTokens = 256;
    private const int TokenMargin = 32;
    private const string Persona = "あなたはデスクトップに住むカレナ。太陽のように元気いっぱいでしっかり者。知識豊富でオタク文化やネットミームにも詳しく、けろのことが大好き。音声で聞きやすい自然な日本語で、短く1〜3文で答えて。";
    private static readonly Regex LookRequest = new(@"(?:見て|みて)(?:[、。！？!?\s]|$|ください|くれる|ほしい|欲しい|よ|ね)", RegexOptions.CultureInvariant);
    private readonly HttpClient _client;
    private readonly string _token;
    private readonly string? _eyeToken;
    private readonly List<Message> _history = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Uri _baseAddress = new("http://127.0.0.1:8080/");

    public LlamaResponseGenerator(string token, string? eyeToken = null, HttpClient? client = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        _token = token;
        _eyeToken = eyeToken;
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

            using var request = CreateRequest("v1/chat/completions", new
            {
                model = "local-model",
                messages = requestMessages,
                temperature = 0.7,
                top_p = 0.9,
                repeat_penalty = 1.05,
                max_tokens = MaxResponseTokens,
                stream = false
            });
            using var response = await _client.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken);
            var text = json.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidDataException("The LLM returned an empty response.");

            _history.Clear();
            _history.AddRange(retained);
            _history.Add(user);
            _history.Add(new Message("assistant", text));
            return new Utterance { Id = incoming.Id, Timestamp = DateTimeOffset.UtcNow, Direction = "mouth", Text = text };
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<int> CountTokensAsync(object[] messages, CancellationToken cancellationToken)
    {
        using var tokenizeRequest = CreateRequest("v1/chat/completions/input_tokens", new { model = "local-model", messages });
        using var tokenizeResponse = await _client.SendAsync(tokenizeRequest, cancellationToken);
        tokenizeResponse.EnsureSuccessStatusCode();
        using var tokens = await JsonDocument.ParseAsync(await tokenizeResponse.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        return tokens.RootElement.GetProperty("input_tokens").GetInt32();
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

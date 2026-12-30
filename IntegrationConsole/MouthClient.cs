using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Globalization;
using MouthSpike;

namespace IntegrationConsole;

public enum ConsoleVoiceMode
{
    Fixed,
    Random
}

public sealed record ConsoleVoiceSettings(string VoiceCaption, string StyleCaption, ulong Seed)
{
    public static ConsoleVoiceSettings FromEnvironment(Func<string, string?> get)
    {
        var voice = get("INTEGRATION_VOICE_CAPTION") ?? VoiceSettings.DefaultVoiceCaption;
        var style = get("INTEGRATION_STYLE_CAPTION") ?? VoiceSettings.DefaultStyleCaption;
        var seedText = get("INTEGRATION_VOICE_SEED");
        var seed = VoiceSettings.DefaultSeed;
        if (seedText is not null &&
            !ulong.TryParse(seedText, NumberStyles.None, CultureInfo.InvariantCulture, out seed))
            throw new ArgumentException("INTEGRATION_VOICE_SEED must be an unsigned 64-bit integer.");
        if (!new VoiceSettings(voice, style, seed).IsValid())
            throw new ArgumentException("Integration voice and style captions must be nonempty and at most 4096 characters.");
        return new ConsoleVoiceSettings(voice, style, seed);
    }
}

public sealed class MouthClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly Uri _baseAddress;
    private readonly string _token;
    private readonly ConsoleVoiceMode _voiceMode;
    private readonly Action<string> _log;
    private readonly string? _styleCaption;
    private readonly Func<string?>? _styleCaptionProvider;
    private readonly ConsoleVoiceSettings _voiceSettings;
    private static readonly JsonSerializerOptions RequestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.Default
    };

    public ConsoleVoiceMode VoiceMode => _voiceMode;

    public MouthClient(string token, Uri? baseAddress = null, HttpClient? httpClient = null,
        ConsoleVoiceMode voiceMode = ConsoleVoiceMode.Fixed, Action<string>? log = null,
        string? styleCaption = null, Func<string?>? styleCaptionProvider = null,
        ConsoleVoiceSettings? voiceSettings = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (!Enum.IsDefined(voiceMode)) throw new ArgumentOutOfRangeException(nameof(voiceMode));
        _baseAddress = baseAddress ?? new Uri("http://127.0.0.1:9878/");
        if (!_baseAddress.IsAbsoluteUri || !_baseAddress.IsLoopback ||
            (_baseAddress.Scheme != Uri.UriSchemeHttp && _baseAddress.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("The mouth endpoint must use HTTP(S) on the local machine.", nameof(baseAddress));

        _token = token;
        _httpClient = httpClient ?? new HttpClient();
        _voiceMode = voiceMode;
        _log = log ?? (message => ConsoleLog.Write("mouth", message, ConsoleColor.DarkMagenta));
        _styleCaption = styleCaption;
        _styleCaptionProvider = styleCaptionProvider;
        _voiceSettings = voiceSettings ?? new ConsoleVoiceSettings(
            VoiceSettings.DefaultVoiceCaption, VoiceSettings.DefaultStyleCaption, VoiceSettings.DefaultSeed);
        if (!new VoiceSettings(_voiceSettings.VoiceCaption, _voiceSettings.StyleCaption, _voiceSettings.Seed).IsValid())
            throw new ArgumentException("Invalid integration voice settings.", nameof(voiceSettings));
    }

    public async Task<bool> IsSpeakingAsync(CancellationToken cancellationToken)
        => (await GetStatusAsync(cancellationToken)).IsSpeaking;

    public async Task<GuardSnapshot> GetStatusAsync(CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, new Uri(_baseAddress, "status"));
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<GuardSnapshot>(cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("The mouth service returned an empty guard status.");
    }

    public async Task<SpeakResponse> SpeakAsync(
        Guid id, DateTimeOffset timestamp, string text, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Post, new Uri(_baseAddress, "speak"));
        var styleCaption = _styleCaptionProvider?.Invoke() ?? _styleCaption ?? _voiceSettings.StyleCaption;
        var body = _voiceMode == ConsoleVoiceMode.Fixed
            ? new SpeakRequest(id, timestamp, text, _voiceSettings.VoiceCaption,
                styleCaption, _voiceSettings.Seed)
            : new SpeakRequest(id, timestamp, text, _voiceSettings.VoiceCaption,
                styleCaption, RandomSeed: true);
        var json = JsonSerializer.Serialize(body, RequestJsonOptions);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        _log($"POST /speak request {json}");
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<SpeakResponse>(
                options: RequestJsonOptions, cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("The mouth service returned an empty response.");
        if (result.Id != id)
            throw new InvalidDataException("The mouth service returned a mismatched utterance ID.");
        return result;
    }

    public async Task<SpeakResponse> SpeakStreamingAsync(Guid id, IAsyncEnumerable<string> sentences,
        CancellationToken cancellationToken)
    {
        await using var enumerator = sentences.GetAsyncEnumerator(cancellationToken);
        if (!await enumerator.MoveNextAsync())
            throw new InvalidDataException("Streaming response produced no speech.");
        using var request = CreateRequest(HttpMethod.Post, new Uri(_baseAddress, "speak"));
        var styleCaption = _styleCaptionProvider?.Invoke() ?? _styleCaption ?? _voiceSettings.StyleCaption;
        var first = _voiceMode == ConsoleVoiceMode.Fixed
            ? new SpeakRequest(id, DateTimeOffset.UtcNow, enumerator.Current, _voiceSettings.VoiceCaption,
                styleCaption, _voiceSettings.Seed)
            : new SpeakRequest(id, DateTimeOffset.UtcNow, enumerator.Current, _voiceSettings.VoiceCaption,
                styleCaption, RandomSeed: true);
        request.Content = new SentenceStreamContent(first, enumerator, _log);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<SpeakResponse>(
            options: RequestJsonOptions, cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("The mouth service returned an empty response.");
        if (result.Id != id || result.FirstPlaybackStartedAt is null)
            throw new InvalidDataException("The mouth service returned invalid streaming playback timings.");
        return result;
    }

    private sealed class SentenceStreamContent : HttpContent
    {
        private readonly SpeakRequest _first;
        private readonly IAsyncEnumerator<string> _sentences;
        private readonly Action<string> _log;

        public SentenceStreamContent(SpeakRequest first, IAsyncEnumerator<string> sentences, Action<string> log)
        {
            _first = first;
            _sentences = sentences;
            _log = log;
            Headers.ContentType = new MediaTypeHeaderValue("application/x-ndjson") { CharSet = "utf-8" };
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
            var json = JsonSerializer.Serialize(_first, RequestJsonOptions);
            _log($"POST /speak streaming request {json}");
            await writer.WriteLineAsync(json.AsMemory(), cancellationToken);
            await writer.FlushAsync(cancellationToken);
            while (await _sentences.MoveNextAsync())
            {
                json = JsonSerializer.Serialize(_sentences.Current, RequestJsonOptions);
                _log($"POST /speak streaming sentence {json}");
                await writer.WriteLineAsync(json.AsMemory(), cancellationToken);
                await writer.FlushAsync(cancellationToken);
            }
        }
    }

    public void Dispose() => _httpClient.Dispose();

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return request;
    }
}

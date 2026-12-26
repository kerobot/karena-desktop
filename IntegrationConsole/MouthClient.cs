using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using MouthSpike;

namespace IntegrationConsole;

public enum ConsoleVoiceMode
{
    Fixed,
    Random
}

public sealed class MouthClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly Uri _baseAddress;
    private readonly string _token;
    private readonly ConsoleVoiceMode _voiceMode;
    private readonly Action<string> _log;
    private static readonly JsonSerializerOptions RequestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.Default
    };

    public ConsoleVoiceMode VoiceMode => _voiceMode;

    public MouthClient(string token, Uri? baseAddress = null, HttpClient? httpClient = null,
        ConsoleVoiceMode voiceMode = ConsoleVoiceMode.Fixed, Action<string>? log = null)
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
        var body = _voiceMode == ConsoleVoiceMode.Fixed
            ? new SpeakRequest(id, timestamp, text, VoiceSettings.DefaultVoiceCaption,
                VoiceSettings.DefaultStyleCaption, VoiceSettings.DefaultSeed)
            : new SpeakRequest(id, timestamp, text, VoiceSettings.DefaultVoiceCaption,
                VoiceSettings.DefaultStyleCaption, RandomSeed: true);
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

    public void Dispose() => _httpClient.Dispose();

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return request;
    }
}

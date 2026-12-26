using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MouthSpike;

public interface ITextToSpeechClient
{
    Task<byte[]> SynthesizeAsync(string text, CancellationToken cancellationToken = default);
    Task<byte[]> SynthesizeAsync(string text, VoiceSettings? settings, CancellationToken cancellationToken = default) =>
        SynthesizeAsync(text, cancellationToken);

    async Task<SynthesizedSpeech> SynthesizeWithVoiceAsync(
        string text, VoiceSettings? settings = null, CancellationToken cancellationToken = default)
    {
        var selected = settings ?? new VoiceSettings();
        var seed = selected.RandomSeed ? VoiceSettings.CreateRandomSeed() :
            selected.Seed ?? VoiceSettings.DefaultSeed;
        var resolved = new VoiceSettings(
            selected.VoiceCaption ?? VoiceSettings.DefaultVoiceCaption,
            selected.StyleCaption ?? VoiceSettings.DefaultStyleCaption,
            seed);
        var audio = await SynthesizeAsync(text, resolved, cancellationToken).ConfigureAwait(false);
        return new SynthesizedSpeech(audio, resolved);
    }
}

public sealed record SynthesizedSpeech(byte[] Audio, VoiceSettings VoiceSettings);

public sealed class IrodoriTtsClient : ITextToSpeechClient
{
    private readonly HttpClient _httpClient;
    private readonly Uri _speechEndpoint;
    private readonly string _model;
    private readonly string _voice;
    private readonly string? _voiceCaption;
    private readonly string? _styleCaption;
    private readonly ulong? _seed;
    private readonly Action<string> _log;

    public IrodoriTtsClient(
        HttpClient httpClient, Uri baseAddress, string token, string model, string voice = "default",
        string? voiceCaption = null, string? styleCaption = null, ulong? seed = VoiceSettings.DefaultSeed,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(baseAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(voice);
        if (voiceCaption is not null) ArgumentException.ThrowIfNullOrWhiteSpace(voiceCaption);
        if (styleCaption is not null) ArgumentException.ThrowIfNullOrWhiteSpace(styleCaption);

        if (!baseAddress.IsAbsoluteUri || (baseAddress.Scheme != Uri.UriSchemeHttp && baseAddress.Scheme != Uri.UriSchemeHttps) || !baseAddress.IsLoopback)
        {
            throw new ArgumentException("The TTS endpoint must use HTTP(S) on the local machine.", nameof(baseAddress));
        }

        _httpClient = httpClient;
        _speechEndpoint = new Uri(EnsureTrailingSlash(baseAddress), "v1/audio/speech");
        _model = model;
        _voice = voice;
        _voiceCaption = voiceCaption ?? VoiceSettings.DefaultVoiceCaption;
        _styleCaption = styleCaption ?? VoiceSettings.DefaultStyleCaption;
        _seed = seed;
        _log = log ?? Console.Error.WriteLine;
        Token = token;
    }

    private string Token { get; }

    public Task<byte[]> SynthesizeAsync(string text, CancellationToken cancellationToken = default) =>
        SynthesizeAsync(text, null, cancellationToken);

    public async Task<byte[]> SynthesizeAsync(
        string text, VoiceSettings? settings, CancellationToken cancellationToken = default)
        => (await SynthesizeWithVoiceAsync(text, settings, cancellationToken).ConfigureAwait(false)).Audio;

    public async Task<SynthesizedSpeech> SynthesizeWithVoiceAsync(
        string text, VoiceSettings? settings = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (settings is not null && !settings.IsValid())
            throw new ArgumentException("Invalid voice settings.", nameof(settings));
        var voiceCaption = settings?.VoiceCaption ?? _voiceCaption;
        var styleCaption = settings?.StyleCaption ?? _styleCaption;
        var seed = settings?.RandomSeed == true ? null : settings?.Seed ?? _seed;
        if (seed is null)
            seed = VoiceSettings.CreateRandomSeed();
        _log($"synthesis voice {JsonSerializer.Serialize(new { seed, voiceCaption, styleCaption })}");

        using var request = new HttpRequestMessage(HttpMethod.Post, _speechEndpoint)
        {
            Content = JsonContent.Create(new
            {
                model = _model,
                input = text,
                voice = _voice,
                response_format = "wav",
                voice_caption = voiceCaption,
                style_caption = styleCaption,
                seed
            }, options: new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var audio = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (audio.Length == 0)
        {
            throw new InvalidDataException("The TTS service returned an empty audio response.");
        }

        return new SynthesizedSpeech(audio, new VoiceSettings(voiceCaption, styleCaption, seed));
    }

    private static Uri EnsureTrailingSlash(Uri uri) =>
        uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal) ? uri : new Uri(uri.AbsoluteUri + "/", UriKind.Absolute);
}

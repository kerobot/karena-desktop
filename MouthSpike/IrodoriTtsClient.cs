using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MouthSpike;

public interface ITextToSpeechClient
{
    VoiceSettings ResolveVoiceSettings(VoiceSettings? settings)
    {
        var selected = settings ?? new VoiceSettings();
        return selected.RandomSeed
            ? selected with { Seed = VoiceSettings.CreateRandomSeed(), RandomSeed = false, RandomVoice = true }
            : selected;
    }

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

public enum IrodoriTtsApiMode
{
    Native,
    OpenAiCompatible
}

public sealed class IrodoriTtsClient : ITextToSpeechClient
{
    private readonly HttpClient _httpClient;
    private readonly Uri _speechEndpoint;
    private readonly string? _model;
    private readonly string _voice;
    private readonly string? _voiceCaption;
    private readonly string? _styleCaption;
    private readonly ulong? _seed;
    private readonly IrodoriTtsApiMode _apiMode;
    private readonly Action<string> _log;
    private readonly string? _referenceAudio;

    public IrodoriTtsClient(
        HttpClient httpClient, Uri baseAddress, string token, string? model, string voice = "default",
        string? voiceCaption = null, string? styleCaption = null, ulong? seed = VoiceSettings.DefaultSeed,
        Action<string>? log = null, IrodoriTtsApiMode apiMode = IrodoriTtsApiMode.Native,
        string? referenceAudio = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(baseAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (apiMode == IrodoriTtsApiMode.OpenAiCompatible)
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(voice);
        if (voiceCaption is not null) ArgumentException.ThrowIfNullOrWhiteSpace(voiceCaption);
        if (styleCaption is not null) ArgumentException.ThrowIfNullOrWhiteSpace(styleCaption);
        if (!Enum.IsDefined(apiMode)) throw new ArgumentOutOfRangeException(nameof(apiMode));
        if (referenceAudio is not null &&
            (!Path.IsPathFullyQualified(referenceAudio) || referenceAudio.StartsWith(@"\\", StringComparison.Ordinal) ||
             referenceAudio.StartsWith("//", StringComparison.Ordinal)))
            throw new ArgumentException("Reference audio must be an absolute local path.", nameof(referenceAudio));

        if (!baseAddress.IsAbsoluteUri || (baseAddress.Scheme != Uri.UriSchemeHttp && baseAddress.Scheme != Uri.UriSchemeHttps) || !baseAddress.IsLoopback)
        {
            throw new ArgumentException("The TTS endpoint must use HTTP(S) on the local machine.", nameof(baseAddress));
        }

        _httpClient = httpClient;
        _speechEndpoint = new Uri(EnsureTrailingSlash(baseAddress),
            apiMode == IrodoriTtsApiMode.Native ? "v1/irodori/synthesize" : "v1/audio/speech");
        _model = model;
        _voice = voice;
        _voiceCaption = voiceCaption ?? VoiceSettings.DefaultVoiceCaption;
        _styleCaption = styleCaption ?? VoiceSettings.DefaultStyleCaption;
        _seed = seed;
        _apiMode = apiMode;
        _referenceAudio = referenceAudio;
        _log = log ?? Console.Error.WriteLine;
        Token = token;
    }

    private string Token { get; }

    public void LogConfiguration()
    {
        _log($"TTS configuration {JsonSerializer.Serialize(new
        {
            apiMode = ApiModeName,
            endpoint = _speechEndpoint.AbsoluteUri,
            voice = _voice,
            seedMode = _seed is null ? "random" : "fixed",
            seed = _seed,
            voiceCaptionConfigured = _apiMode == IrodoriTtsApiMode.Native && _voiceCaption is not null,
            styleCaptionIncluded = _styleCaption is not null,
            referenceAudioConfigured = _apiMode == IrodoriTtsApiMode.Native && _referenceAudio is not null
        })}");
    }

    public Task<byte[]> SynthesizeAsync(string text, CancellationToken cancellationToken = default) =>
        SynthesizeAsync(text, null, cancellationToken);

    public VoiceSettings ResolveVoiceSettings(VoiceSettings? settings)
    {
        var selected = settings ?? new VoiceSettings();
        var random = selected.RandomSeed || (selected.Seed is null && _seed is null);
        return selected with
        {
            Seed = random ? VoiceSettings.CreateRandomSeed() : selected.Seed ?? _seed,
            RandomSeed = false,
            RandomVoice = random
        };
    }

    public async Task<byte[]> SynthesizeAsync(
        string text, VoiceSettings? settings, CancellationToken cancellationToken = default)
        => (await SynthesizeWithVoiceAsync(text, settings, cancellationToken).ConfigureAwait(false)).Audio;

    public async Task<SynthesizedSpeech> SynthesizeWithVoiceAsync(
        string text, VoiceSettings? settings = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (settings is not null && !settings.IsValid())
            throw new ArgumentException("Invalid voice settings.", nameof(settings));
        var voiceCaption = settings?.VoiceCaption ?? _voiceCaption ?? VoiceSettings.DefaultVoiceCaption;
        var styleCaption = settings?.StyleCaption ?? _styleCaption ?? VoiceSettings.DefaultStyleCaption;
        var randomSeed = settings?.RandomVoice == true || settings?.RandomSeed == true || (settings?.Seed is null && _seed is null);
        var seed = settings?.RandomSeed == true ? null : settings?.Seed ?? _seed;
        if (seed is null)
            seed = VoiceSettings.CreateRandomSeed();
        var referenceAudio = _apiMode == IrodoriTtsApiMode.Native && !randomSeed ? _referenceAudio : null;
        if (referenceAudio is not null)
        {
            if (!File.Exists(referenceAudio))
            {
                _log("The configured reference audio does not exist.");
                throw new FileNotFoundException("The configured reference audio does not exist.", referenceAudio);
            }
            voiceCaption = null;
        }
        if (_apiMode == IrodoriTtsApiMode.OpenAiCompatible)
            voiceCaption = null;
        _log($"synthesis voice {JsonSerializer.Serialize(new
        {
            apiMode = ApiModeName,
            endpoint = _speechEndpoint.AbsoluteUri,
            voice = _voice,
            seedMode = randomSeed ? "random" : "fixed",
            seed,
            voiceCaption,
            styleCaption,
            referenceAudio = referenceAudio is not null
        })}");

        using var request = new HttpRequestMessage(HttpMethod.Post, _speechEndpoint)
        {
            Content = JsonContent.Create(CreatePayload(text, voiceCaption, styleCaption, seed.Value, referenceAudio),
                options: new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull })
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

        return new SynthesizedSpeech(audio, new VoiceSettings(voiceCaption ?? "", styleCaption, seed));
    }

    private object CreatePayload(string text, string? voiceCaption, string styleCaption, ulong seed, string? referenceAudio) =>
        _apiMode switch
        {
            IrodoriTtsApiMode.Native => new
            {
                text,
                response_format = "wav",
                voice_caption = voiceCaption,
                style_caption = styleCaption,
                reference_audio = referenceAudio,
                seed
            },
            IrodoriTtsApiMode.OpenAiCompatible => new
            {
                model = _model!,
                input = text,
                voice = _voice,
                response_format = "wav",
                irodori = new
                {
                    style_caption = styleCaption,
                    seed
                }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(_apiMode))
        };

    private string ApiModeName => _apiMode == IrodoriTtsApiMode.Native ? "rust" : "official";

    private static Uri EnsureTrailingSlash(Uri uri) =>
        uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal) ? uri : new Uri(uri.AbsoluteUri + "/", UriKind.Absolute);
}

using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace MouthSpike;

public interface ITextToSpeechClient
{
    Task<byte[]> SynthesizeAsync(string text, CancellationToken cancellationToken = default);
}

public sealed class IrodoriTtsClient : ITextToSpeechClient
{
    private readonly HttpClient _httpClient;
    private readonly Uri _speechEndpoint;
    private readonly string _model;
    private readonly string _voice;

    public IrodoriTtsClient(HttpClient httpClient, Uri baseAddress, string token, string model, string voice = "default")
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(baseAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(voice);

        if (!baseAddress.IsAbsoluteUri || (baseAddress.Scheme != Uri.UriSchemeHttp && baseAddress.Scheme != Uri.UriSchemeHttps) || !baseAddress.IsLoopback)
        {
            throw new ArgumentException("The TTS endpoint must use HTTP(S) on the local machine.", nameof(baseAddress));
        }

        _httpClient = httpClient;
        _speechEndpoint = new Uri(EnsureTrailingSlash(baseAddress), "v1/audio/speech");
        _model = model;
        _voice = voice;
        Token = token;
    }

    private string Token { get; }

    public async Task<byte[]> SynthesizeAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        using var request = new HttpRequestMessage(HttpMethod.Post, _speechEndpoint)
        {
            Content = JsonContent.Create(new
            {
                model = _model,
                input = text,
                voice = _voice,
                response_format = "wav"
            })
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

        return audio;
    }

    private static Uri EnsureTrailingSlash(Uri uri) =>
        uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal) ? uri : new Uri(uri.AbsoluteUri + "/", UriKind.Absolute);
}

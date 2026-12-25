using System.Net.Http.Headers;
using System.Net.Http.Json;
using MouthSpike;

namespace IntegrationConsole;

public sealed class MouthClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly Uri _baseAddress;
    private readonly string _token;

    public MouthClient(string token, Uri? baseAddress = null, HttpClient? httpClient = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        _baseAddress = baseAddress ?? new Uri("http://127.0.0.1:9878/");
        if (!_baseAddress.IsAbsoluteUri || !_baseAddress.IsLoopback ||
            (_baseAddress.Scheme != Uri.UriSchemeHttp && _baseAddress.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("The mouth endpoint must use HTTP(S) on the local machine.", nameof(baseAddress));

        _token = token;
        _httpClient = httpClient ?? new HttpClient();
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
        request.Content = JsonContent.Create(new SpeakRequest(id, timestamp, text));
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<SpeakResponse>(cancellationToken: cancellationToken)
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

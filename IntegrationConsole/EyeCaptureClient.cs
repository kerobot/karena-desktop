using System.Diagnostics;
using System.Net.Http.Headers;

namespace IntegrationConsole;

internal static class EyeCaptureClient
{
    public static async Task CaptureAsync(string token, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:9877/capture");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var watch = Stopwatch.StartNew();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Eye capture failed with HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentType?.MediaType != "image/jpeg")
            throw new InvalidDataException("Eye capture returned an unexpected content type.");
        await response.Content.CopyToAsync(Stream.Null, cancellationToken);
        watch.Stop();

        var width = response.Headers.GetValues("X-Image-Width").Single();
        var height = response.Headers.GetValues("X-Image-Height").Single();
        var captureMs = response.Headers.GetValues("X-Capture-Ms").Single();
        ConsoleLog.Write("eye", $"capture {width}x{height}; service {captureMs} ms; round trip {watch.Elapsed.TotalMilliseconds:F0} ms",
            ConsoleColor.Magenta);
    }
}

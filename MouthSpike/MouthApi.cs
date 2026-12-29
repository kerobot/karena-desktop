using System.Net;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace MouthSpike;

public sealed record SpeakRequest(Guid Id, DateTimeOffset Timestamp, string Text,
    string? VoiceCaption = null, string? StyleCaption = null, ulong? Seed = null, bool RandomSeed = false);
public sealed record SpeakResponse(
    Guid Id, double SynthesisMs, double PlaybackMs, ulong Seed, string VoiceCaption, string StyleCaption,
    DateTimeOffset? FirstPlaybackStartedAt = null);

public static class MouthApi
{
    public static WebApplication Create(SpeechPlaybackQueue queue, SpeechActivityGuard guard, string token)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 9878);
            options.Limits.MaxRequestBodySize = 16 * 1024;
            options.Limits.MaxConcurrentConnections = 8;
        });
        var app = builder.Build();
        var service = new MouthApiService(queue, guard, token);
        app.MapGet("/status", (HttpContext context) => service.HandleStatusAsync(context));
        app.MapPost("/speak", (HttpContext context) => service.HandleSpeakAsync(context));
        return app;
    }
}

public sealed class MouthApiService
{
    private static readonly TimeSpan Freshness = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SpeechPlaybackQueue _queue;
    private readonly SpeechActivityGuard _guard;
    private readonly string _token;
    private readonly TimeProvider _clock;
    private readonly object _sync = new();
    private readonly Dictionary<Guid, DateTimeOffset> _seen = [];

    public MouthApiService(
        SpeechPlaybackQueue queue, SpeechActivityGuard guard, string token, TimeProvider? clock = null)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        _token = token;
        _clock = clock ?? TimeProvider.System;
    }

    public Task HandleStatusAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsAuthorized(context, _token))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        return context.Response.WriteAsJsonAsync(_guard.Snapshot());
    }

    public async Task HandleSpeakAsync(HttpContext context)
    {
        var acceptedAt = Stopwatch.GetTimestamp();
        context.Response.Headers.CacheControl = "no-store";
        if (!IsAuthorized(context, _token))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var streamTimeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        streamTimeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var reader = context.Request.ContentType?.Split(';')[0].Trim() == "application/x-ndjson"
            ? new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true)
            : null;
        SpeakRequest? request;
        try
        {
            request = reader is null
                ? await context.Request.ReadFromJsonAsync<SpeakRequest>(context.RequestAborted)
                : JsonSerializer.Deserialize<SpeakRequest>(
                    await reader.ReadLineAsync(streamTimeout.Token) ?? "", JsonOptions);
        }
        catch (BadHttpRequestException exception)
        {
            context.Response.StatusCode = exception.StatusCode;
            return;
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        catch (OperationCanceledException)
        {
            context.Response.StatusCode = StatusCodes.Status408RequestTimeout;
            return;
        }

        var now = _clock.GetUtcNow();
        if (request is null || request.Id == Guid.Empty || string.IsNullOrWhiteSpace(request.Text) ||
            request.Text.Length > 4096 || request.Timestamp == default ||
            now - request.Timestamp > Freshness || request.Timestamp - now > Freshness ||
            !new VoiceSettings(request.VoiceCaption, request.StyleCaption, request.Seed, request.RandomSeed).IsValid())
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        lock (_sync)
        {
            foreach (var id in _seen.Where(entry => now - entry.Value > Freshness).Select(entry => entry.Key).ToArray())
                _seen.Remove(id);
            if (!_seen.TryAdd(request.Id, request.Timestamp))
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                return;
            }
        }

        try
        {
            var settings = new VoiceSettings(request.VoiceCaption, request.StyleCaption, request.Seed, request.RandomSeed);
            var timings = reader is null
                ? await _queue.EnqueueWithTimingsAsync(request.Text, utteranceId: request.Id,
                    voiceSettings: settings, acceptedAt: acceptedAt)
                : await _queue.EnqueueStreamingAsync(ReadSentencesAsync(reader, request.Text, streamTimeout.Token),
                    streamTimeout.Token, request.Id, settings, acceptedAt);
            if (context.RequestAborted.IsCancellationRequested)
                return;
            await context.Response.WriteAsJsonAsync(
                new SpeakResponse(request.Id, timings.SynthesisMilliseconds, timings.PlaybackMilliseconds,
                    timings.Seed, timings.VoiceCaption, timings.StyleCaption, timings.FirstPlaybackStartedAt),
                context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
        catch (Exception)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
    }

    private static async IAsyncEnumerable<string> ReadSentencesAsync(StreamReader reader, string first,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return first;
        var characters = first.Length;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            var sentence = JsonSerializer.Deserialize<string>(line, JsonOptions);
            if (string.IsNullOrWhiteSpace(sentence) || sentence.Length > 4096 - characters)
                throw new InvalidDataException("Invalid streaming sentence or utterance too long.");
            characters += sentence.Length;
            yield return sentence;
        }
    }

    private static bool IsAuthorized(HttpContext context, string token)
    {
        var supplied = context.Request.Headers.Authorization.ToString();
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(supplied)),
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat("Bearer ", token))));
    }
}

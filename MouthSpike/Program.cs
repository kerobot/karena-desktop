using System.Text;
using MouthSpike;

var utf8 = new UTF8Encoding(false);
Console.InputEncoding = utf8;
Console.OutputEncoding = utf8;
Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });

if (args is ["--serve"])
{
    if (!CommandLineOptions.TryParse(["server"], Environment.GetEnvironmentVariable, out var serveOptions, out var serveError))
    {
        Console.Error.WriteLine(serveError);
        return 2;
    }
    var tailSetting = Environment.GetEnvironmentVariable("MOUTH_GUARD_TAIL_MS");
    if (tailSetting is not null &&
        (!int.TryParse(tailSetting, out var tailValue) || tailValue is < 0 or > 60000))
    {
        Console.Error.WriteLine("MOUTH_GUARD_TAIL_MS must be an integer between 0 and 60000.");
        return 2;
    }
    var guardTail = TimeSpan.FromMilliseconds(tailSetting is null ? 1500 : int.Parse(tailSetting));
    var apiToken = Environment.GetEnvironmentVariable("MOUTH_SPIKE_API_TOKEN");
    var ttsToken = Environment.GetEnvironmentVariable("IRODORI_TTS_TOKEN");
    var serveModel = Environment.GetEnvironmentVariable("IRODORI_TTS_MODEL");
    if (string.IsNullOrWhiteSpace(apiToken) || string.IsNullOrWhiteSpace(ttsToken) ||
        string.IsNullOrWhiteSpace(serveModel))
    {
        Console.Error.WriteLine("Set MOUTH_SPIKE_API_TOKEN, IRODORI_TTS_TOKEN, and IRODORI_TTS_MODEL.");
        return 2;
    }

    var serveEndpoint = Environment.GetEnvironmentVariable("IRODORI_TTS_URL") ?? "http://127.0.0.1:9880/";
    using var serveHttpClient = new HttpClient();
    using var serveGuard = new SpeechActivityGuard(message =>
        Console.Error.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff zzz} [mouth] {message}"));
    var serveTtsClient = new IrodoriTtsClient(serveHttpClient, new Uri(serveEndpoint), ttsToken, serveModel,
        Environment.GetEnvironmentVariable("IRODORI_TTS_VOICE") ?? "default",
        serveOptions!.VoiceCaption, serveOptions.StyleCaption, serveOptions.Seed,
        message => Console.Error.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff zzz} [mouth] {message}"));
    await using var serveQueue = new SpeechPlaybackQueue(serveTtsClient, new NAudioWavePlayer(), serveGuard,
        guardTail, message => Console.Error.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff zzz} [mouth] {message}"));
    await using var app = MouthApi.Create(serveQueue, serveGuard, apiToken);
    Console.Error.WriteLine("Mouth API listening on 127.0.0.1:9878.");
    await app.RunAsync();
    return 0;
}

if (!CommandLineOptions.TryParse(args, Environment.GetEnvironmentVariable, out var options, out var error))
{
    Console.Error.WriteLine(error);
    Console.Error.WriteLine("Usage: MouthSpike [--voice-caption <text>] [--style-caption <text>] [--seed <uint64>] <text to speak> [<next text to speak> ...]");
    return 2;
}

var token = Environment.GetEnvironmentVariable("IRODORI_TTS_TOKEN");
var model = Environment.GetEnvironmentVariable("IRODORI_TTS_MODEL");
if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(model))
{
    Console.Error.WriteLine("Set IRODORI_TTS_TOKEN and IRODORI_TTS_MODEL before running.");
    return 2;
}

var endpoint = Environment.GetEnvironmentVariable("IRODORI_TTS_URL") ?? "http://127.0.0.1:9880/";
var voice = Environment.GetEnvironmentVariable("IRODORI_TTS_VOICE") ?? "default";
using var httpClient = new HttpClient();
using var guard = new SpeechActivityGuard();
var ttsClient = new IrodoriTtsClient(
    httpClient, new Uri(endpoint), token, model, voice,
    options!.VoiceCaption, options.StyleCaption, options.Seed);
await using var queue = new SpeechPlaybackQueue(ttsClient, new NAudioWavePlayer(), guard);
foreach (var text in options.Texts)
{
    await queue.EnqueueAsync(text);
}

return 0;

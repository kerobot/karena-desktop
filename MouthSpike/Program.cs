using MouthSpike;

if (args.Length == 0 || args.Any(string.IsNullOrWhiteSpace))
{
    Console.Error.WriteLine("Usage: MouthSpike <text to speak> [<next text to speak> ...]");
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
var ttsClient = new IrodoriTtsClient(httpClient, new Uri(endpoint), token, model, voice);
await using var queue = new SpeechPlaybackQueue(ttsClient, new NAudioWavePlayer(), guard);
foreach (var text in args)
{
    await queue.EnqueueAsync(text);
}

return 0;

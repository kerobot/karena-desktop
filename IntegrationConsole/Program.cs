using System.Text;
using Bridge;
using IntegrationConsole;

var utf8 = new UTF8Encoding(false);
Console.InputEncoding = utf8;
Console.OutputEncoding = utf8;
Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
var arguments = args.ToHashSet(StringComparer.Ordinal);
if (args.Any(argument => argument is not ("--bridge" or "--capture-eye")) ||
    (arguments.Contains("--bridge") && arguments.Contains("--capture-eye")) || arguments.Count != args.Length)
{
    Console.Error.WriteLine("Usage: IntegrationConsole [--bridge] | --capture-eye");
    return 2;
}

if (arguments.Contains("--capture-eye"))
{
    var eyeToken = Environment.GetEnvironmentVariable("EYE_SPIKE_TOKEN");
    if (string.IsNullOrWhiteSpace(eyeToken))
    {
        ConsoleLog.Write("error", "EYE_SPIKE_TOKEN must be set for eye capture.", ConsoleColor.Red);
        return 2;
    }

    try
    {
        await EyeCaptureClient.CaptureAsync(eyeToken, CancellationToken.None);
        return 0;
    }
    catch (Exception exception)
    {
        ConsoleLog.Write("error", $"Eye capture failed: {exception.Message}", ConsoleColor.Red);
        return 1;
    }
}

var mouthToken = Environment.GetEnvironmentVariable("MOUTH_SPIKE_API_TOKEN");
var earToken = Environment.GetEnvironmentVariable("EAR_SPIKE_API_TOKEN");
var vadModel = Environment.GetEnvironmentVariable("SILERO_VAD_MODEL");
var whisperModel = Environment.GetEnvironmentVariable("WHISPER_MODEL");
if (string.IsNullOrWhiteSpace(mouthToken) || string.IsNullOrWhiteSpace(earToken) ||
    string.IsNullOrWhiteSpace(vadModel) ||
    string.IsNullOrWhiteSpace(whisperModel))
{
    Console.Error.WriteLine("Set EAR_SPIKE_API_TOKEN, MOUTH_SPIKE_API_TOKEN, SILERO_VAD_MODEL, and WHISPER_MODEL.");
    Console.Error.WriteLine("Usage: IntegrationConsole [--bridge] | --capture-eye");
    return 2;
}

var mouthUrl = Environment.GetEnvironmentVariable("MOUTH_SPIKE_API_URL") ?? "http://127.0.0.1:9878/";
SpeechFilterOptions filterOptions;
TimeSpan conversationDuration;
try
{
    filterOptions = SpeechFilterOptions.FromEnvironment(Environment.GetEnvironmentVariable);
    conversationDuration = ConversationMode.DurationFromEnvironment(Environment.GetEnvironmentVariable);
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}
using var mouth = new MouthClient(mouthToken, new Uri(mouthUrl));
using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};
await using var earEvents = new EarEventServer(earToken);
try
{
    await earEvents.StartAsync(shutdown.Token);
    ConsoleLog.Write("ear", "NDJSON events available on 127.0.0.1:9879/events.", ConsoleColor.DarkCyan);
}
catch (Exception exception)
{
    ConsoleLog.Write("error", $"Ear event API could not start ({exception.GetType().Name}).", ConsoleColor.Red);
    return 1;
}

if (!arguments.Contains("--bridge"))
{
    var listener = new EarListener(vadModel, whisperModel, mouth, new EchoResponseGenerator(),
        utterance => earEvents.Publish(utterance), filterOptions, conversationDuration, bridgeMode: false);
    try
    {
        await listener.RunAsync(shutdown.Token);
        return 0;
    }
    catch (Exception exception)
    {
        ConsoleLog.Write("error", $"Ear stopped: {exception.Message}", ConsoleColor.Red);
        return 1;
    }
}

var lockPath = Environment.GetEnvironmentVariable("BRIDGE_LOCK_PATH") ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KarenaDesktop", "bridge.lock");
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(lockPath))!);
using var transport = new Utf8LineTransport(Console.OpenStandardInput(), Console.OpenStandardOutput());
try
{
    using var session = new BridgeSession(lockPath, transport, incomingDirection: "mouth");
    var listener = new EarListener(vadModel, whisperModel, mouth, new BridgeResponseGenerator(session),
        utterance => earEvents.Publish(utterance), filterOptions, conversationDuration, bridgeMode: true);
    await listener.RunAsync(shutdown.Token);
    return 0;
}
catch (Exception exception)
{
    ConsoleLog.Write("error", $"Integration console stopped: {exception.Message}", ConsoleColor.Red);
    return 1;
}

using System.Text;
using Bridge;
using IntegrationConsole;

var utf8 = new UTF8Encoding(false);
Console.InputEncoding = utf8;
Console.OutputEncoding = utf8;
Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
var bridgeMode = false;
var captureEye = false;
var voiceModeText = Environment.GetEnvironmentVariable("INTEGRATION_VOICE_MODE") ?? "fixed";
for (var index = 0; index < args.Length; index++)
{
    switch (args[index])
    {
        case "--bridge" when !bridgeMode: bridgeMode = true; break;
        case "--capture-eye" when !captureEye: captureEye = true; break;
        case "--voice-mode" when index + 1 < args.Length:
            voiceModeText = args[++index];
            break;
        default:
            Console.Error.WriteLine("Usage: IntegrationConsole [--bridge] [--voice-mode fixed|random] | --capture-eye");
            return 2;
    }
}

if (!Enum.TryParse<ConsoleVoiceMode>(voiceModeText, ignoreCase: true, out var voiceMode) ||
    !Enum.IsDefined(voiceMode) || (bridgeMode && captureEye))
{
    Console.Error.WriteLine("Voice mode must be 'fixed' or 'random'.");
    Console.Error.WriteLine("Usage: IntegrationConsole [--bridge] [--voice-mode fixed|random] | --capture-eye");
    return 2;
}

if (captureEye)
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
var llmToken = Environment.GetEnvironmentVariable("LLAMA_API_KEY");
var vadModel = Environment.GetEnvironmentVariable("SILERO_VAD_MODEL");
var whisperModel = Environment.GetEnvironmentVariable("WHISPER_MODEL");
if (string.IsNullOrWhiteSpace(mouthToken) || string.IsNullOrWhiteSpace(earToken) ||
    string.IsNullOrWhiteSpace(vadModel) ||
    string.IsNullOrWhiteSpace(whisperModel) || (!bridgeMode && string.IsNullOrWhiteSpace(llmToken)))
{
    Console.Error.WriteLine("Set EAR_SPIKE_API_TOKEN, MOUTH_SPIKE_API_TOKEN, SILERO_VAD_MODEL, WHISPER_MODEL, and (unless using --bridge) LLAMA_API_KEY.");
    Console.Error.WriteLine("Usage: IntegrationConsole [--bridge] [--voice-mode fixed|random] | --capture-eye");
    return 2;
}

var mouthUrl = Environment.GetEnvironmentVariable("MOUTH_SPIKE_API_URL") ?? "http://127.0.0.1:9878/";
SpeechFilterOptions filterOptions;
TimeSpan conversationDuration;
ConsoleVoiceSettings voiceSettings;
try
{
    filterOptions = SpeechFilterOptions.FromEnvironment(Environment.GetEnvironmentVariable);
    conversationDuration = ConversationMode.DurationFromEnvironment(Environment.GetEnvironmentVariable);
    voiceSettings = ConsoleVoiceSettings.FromEnvironment(Environment.GetEnvironmentVariable);
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}
PersonalityMemory memory;
try
{
    memory = PersonalityMemory.FromEnvironment(Environment.GetEnvironmentVariable,
        message => ConsoleLog.Write("memory", message, ConsoleColor.DarkCyan));
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}
using var mouth = new MouthClient(mouthToken, new Uri(mouthUrl), voiceMode: voiceMode,
    styleCaptionProvider: () => memory.StyleCaption, voiceSettings: voiceSettings);
ConsoleLog.Write("voice", $"Voice mode: {voiceMode.ToString().ToLowerInvariant()}.",
    voiceMode == ConsoleVoiceMode.Fixed ? ConsoleColor.Green : ConsoleColor.Yellow);
using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};
if (!bridgeMode)
{
    var streamingSetting = Environment.GetEnvironmentVariable("INTEGRATION_BRAIN_STREAMING");
    var streamingEnabled = !string.Equals(streamingSetting, "0", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(streamingSetting, "false", StringComparison.OrdinalIgnoreCase);
    using var generator = new LlamaResponseGenerator(llmToken!, Environment.GetEnvironmentVariable("EYE_SPIKE_TOKEN"),
        streamingEnabled: streamingEnabled, memory: memory);
    await using var earEvents = new EarEventServer(earToken, generator, mouth, memory);
    try
    {
        await earEvents.StartAsync(shutdown.Token);
        ConsoleLog.Write("ear", "Authenticated chat API available on 127.0.0.1:9879.", ConsoleColor.DarkCyan);
    }
    catch (Exception exception)
    {
        ConsoleLog.Write("error", $"Ear event API could not start ({exception.GetType().Name}).", ConsoleColor.Red);
        return 1;
    }
    var listener = new EarListener(vadModel, whisperModel, mouth, generator,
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
    finally
    {
        using var summaryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await generator.CompleteConversationAsync(summaryTimeout.Token);
    }
}

await using var bridgeEarEvents = new EarEventServer(earToken);
try
{
    await bridgeEarEvents.StartAsync(shutdown.Token);
    ConsoleLog.Write("ear", "NDJSON events available on 127.0.0.1:9879/events.", ConsoleColor.DarkCyan);
}
catch (Exception exception)
{
    ConsoleLog.Write("error", $"Ear event API could not start ({exception.GetType().Name}).", ConsoleColor.Red);
    return 1;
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
        utterance => bridgeEarEvents.Publish(utterance), filterOptions, conversationDuration, bridgeMode: true);
    await listener.RunAsync(shutdown.Token);
    return 0;
}
catch (Exception exception)
{
    ConsoleLog.Write("error", $"Integration console stopped: {exception.Message}", ConsoleColor.Red);
    return 1;
}

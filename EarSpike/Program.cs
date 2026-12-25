using System.Diagnostics;
using System.Globalization;
using System.Text;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisper.net.Logger;

var utf8 = new UTF8Encoding(false);
Console.InputEncoding = utf8;
Console.OutputEncoding = utf8;
Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });

if (!CommandLineOptions.TryParse(args, out var options, out var error))
{
    Console.Error.WriteLine(error);
    Console.Error.WriteLine(CommandLineOptions.Usage);
    return 2;
}

using var logFile = options.LogPath is null
    ? null
    : new StreamWriter(new FileStream(options.LogPath, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
if (logFile is not null)
{
    var originalOut = Console.Out;
    var originalError = Console.Error;
    var synchronizedLog = TextWriter.Synchronized(logFile);
    Console.SetOut(new TeeTextWriter(originalOut, synchronizedLog));
    Console.SetError(new TeeTextWriter(originalError, synchronizedLog));
}

try
{
    var total = Stopwatch.StartNew();
    var samples = WavReader.Read(options.WavPath);
    Console.WriteLine($"WAV: {options.WavPath} ({samples.Length / 16000.0:F2} s); Silero: {options.VadModelPath}; Whisper: {options.WhisperModelPath}");

    var vadTimer = Stopwatch.StartNew();
    using var vad = new SileroVad(options.VadModelPath, options.SilenceMs, options.PaddingMs);
    var segments = vad.FindSegments(samples);
    Console.WriteLine($"VAD: {segments.Count} segments, {vadTimer.Elapsed.TotalSeconds:F2} s (silence={options.SilenceMs} ms, padding={options.PaddingMs} ms)");
    if (segments.Count == 0)
    {
        Console.WriteLine("No speech detected.");
        return 0;
    }

    using var monitor = new GpuMemoryMonitor();
    using var logger = LogProvider.AddLogger((level, message) => Console.WriteLine($"[{level}] {message}"));
    // Restrict the native loader to Vulkan; whisper.cpp may still fall back internally.
#pragma warning disable CS0618
    RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Vulkan];
    using var factory = WhisperFactory.FromPath(options.WhisperModelPath);
    Console.WriteLine($"Loaded native runtime: {RuntimeOptions.LoadedLibrary}");
#pragma warning restore CS0618
    using var processor = factory.CreateBuilder().WithLanguage("ja").Build();
    var recognition = Stopwatch.StartNew();
    foreach (var (start, end) in segments)
    {
        Console.WriteLine($"Speech: {start / 16000.0:F2}-{end / 16000.0:F2} s");
        await foreach (var result in processor.ProcessAsync(samples.AsMemory(start, end - start)))
        {
            Console.WriteLine($"[{start / 16000.0 + result.Start.TotalSeconds:F2}-{start / 16000.0 + result.End.TotalSeconds:F2}] {result.Text}");
        }
    }
    Console.WriteLine($"Recognition: {recognition.Elapsed.TotalSeconds:F2} s; total: {total.Elapsed.TotalSeconds:F2} s");
    monitor.Report();
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}

internal sealed record CommandLineOptions(string WavPath, string VadModelPath, string WhisperModelPath, string? LogPath, int SilenceMs, int PaddingMs)
{
    public const string Usage = "Usage: EarSpike <16kHz-mono-pcm16.wav> <silero_vad.onnx> <whisper-model.bin> [--log <path>] [--silence-ms <ms>] [--padding-ms <ms>]";

    public static bool TryParse(string[] args, out CommandLineOptions options, out string error)
    {
        var positional = new List<string>();
        string? logPath = null;
        var silenceMs = 512;
        var paddingMs = 100;
        var seenLog = false;
        var seenSilence = false;
        var seenPadding = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--log" or "--silence-ms" or "--padding-ms")
            {
                if (i + 1 >= args.Length)
                {
                    options = null!;
                    error = $"Missing value for {arg}.";
                    return false;
                }

                var value = args[++i];
                if (arg == "--log")
                {
                    if (seenLog || string.IsNullOrWhiteSpace(value))
                    {
                        options = null!;
                        error = "--log must be supplied once with a non-empty path.";
                        return false;
                    }
                    seenLog = true;
                    logPath = value;
                }
                else
                {
                    var isSilence = arg == "--silence-ms";
                    if ((isSilence && seenSilence) || (!isSilence && seenPadding) ||
                        !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds) ||
                        milliseconds is < 1 or > 60000)
                    {
                        options = null!;
                        error = $"{arg} must be supplied once with a value between 1 and 60000.";
                        return false;
                    }
                    if (isSilence)
                    {
                        seenSilence = true;
                        silenceMs = milliseconds;
                    }
                    else
                    {
                        seenPadding = true;
                        paddingMs = milliseconds;
                    }
                }
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                options = null!;
                error = $"Unknown option: {arg}";
                return false;
            }
            else
            {
                positional.Add(arg);
            }
        }

        if (positional.Count != 3)
        {
            options = null!;
            error = "Provide exactly three positional paths: WAV, Silero model, and Whisper model.";
            return false;
        }
        options = new CommandLineOptions(positional[0], positional[1], positional[2], logPath, silenceMs, paddingMs);
        error = "";
        return true;
    }
}

internal sealed class TeeTextWriter(TextWriter console, TextWriter log) : TextWriter
{
    public override Encoding Encoding => console.Encoding;

    public override void Write(char value)
    {
        console.Write(value);
        log.Write(value);
    }

    public override void Write(string? value)
    {
        console.Write(value);
        log.Write(value);
    }

    public override void WriteLine(string? value)
    {
        console.WriteLine(value);
        log.WriteLine(value);
    }

    public override void WriteLine()
    {
        console.WriteLine();
        log.WriteLine();
    }

    public override void Flush()
    {
        console.Flush();
        log.Flush();
    }
}

using System.Diagnostics;
using System.Text;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisper.net.Logger;

Console.OutputEncoding = new UTF8Encoding(false);
Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });

if (args.Length != 3)
{
    Console.Error.WriteLine("Usage: EarSpike <16kHz-mono-pcm16.wav> <silero_vad.onnx> <whisper-model.bin>");
    return 2;
}

try
{
    var total = Stopwatch.StartNew();
    var samples = WavReader.Read(args[0]);
    Console.WriteLine($"WAV: {args[0]} ({samples.Length / 16000.0:F2} s); Silero: {args[1]}; Whisper: {args[2]}");

    var vadTimer = Stopwatch.StartNew();
    using var vad = new SileroVad(args[1]);
    var segments = vad.FindSegments(samples);
    Console.WriteLine($"VAD: {segments.Count} segments, {vadTimer.Elapsed.TotalSeconds:F2} s");
    if (segments.Count == 0)
    {
        Console.WriteLine("No speech detected.");
        return 0;
    }

    using var monitor = new GpuMemoryMonitor();
    using var logger = LogProvider.AddConsoleLogging(WhisperLogLevel.Debug);
    // Restrict the native loader to Vulkan; whisper.cpp may still fall back internally.
#pragma warning disable CS0618
    RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Vulkan];
    using var factory = WhisperFactory.FromPath(args[2]);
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

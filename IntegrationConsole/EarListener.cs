using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Bridge;
using MouthSpike;
using NAudio.Wave;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisper.net.Logger;

namespace IntegrationConsole;

internal sealed class EarListener(
    string vadModelPath,
    string whisperModelPath,
    MouthClient mouth,
    IResponseGenerator responseGenerator,
    Action<Utterance> publishEvent,
    bool bridgeMode)
{
    private const string InitialPrompt = "カレナ、カレナさん、カレナちゃん。";
    private readonly UtteranceDeduplicator _deduplicator = new();
    private volatile bool _muted;
    private int _muteGeneration;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Microphone capture and the global mute hotkey require Windows.");

        using var vad = new SileroVad(vadModelPath);
        using var logger = LogProvider.AddLogger((level, message) =>
            ConsoleLog.Write("whisper", $"[{level}] {message}", ConsoleColor.DarkGray));
#pragma warning disable CS0618
        RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Vulkan];
        using var factory = WhisperFactory.FromPath(whisperModelPath);
        using var processor = factory.CreateBuilder()
            .WithLanguage("ja")
            .WithPrompt(InitialPrompt)
            .Build();
#pragma warning restore CS0618

        var frames = Channel.CreateBounded<float[]>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });
        var pendingSamples = new List<float>(512);
        var droppedFrames = 0;
        using var hotkey = new GlobalMuteHotkey(ToggleMute);
        if (!hotkey.IsAvailable)
            ConsoleLog.Write("ear", "Global Ctrl+Shift+F9 unavailable; press M in this console to mute/unmute.",
                ConsoleColor.Yellow);
        else
            ConsoleLog.Write("ear", "Ctrl+Shift+F9 toggles microphone mute.", ConsoleColor.Yellow);

        using var capture = new WaveInEvent
        {
            DeviceNumber = 0,
            WaveFormat = new WaveFormat(16000, 16, 1),
            BufferMilliseconds = 32
        };
        capture.DataAvailable += (_, eventArgs) =>
        {
            if (_muted)
            {
                pendingSamples.Clear();
                return;
            }

            for (var offset = 0; offset + 1 < eventArgs.BytesRecorded; offset += 2)
            {
                pendingSamples.Add(BitConverter.ToInt16(eventArgs.Buffer, offset) / 32768f);
                if (pendingSamples.Count != 512)
                    continue;

                if (!frames.Writer.TryWrite(pendingSamples.ToArray()))
                    Interlocked.Exchange(ref droppedFrames, 1);
                pendingSamples.Clear();
            }
        };
        capture.RecordingStopped += (_, eventArgs) =>
        {
            if (eventArgs.Exception is not null)
                ConsoleLog.Write("ear", $"Microphone stopped: {eventArgs.Exception.Message}", ConsoleColor.Red);
            frames.Writer.TryComplete(eventArgs.Exception);
        };

        capture.StartRecording();
        ConsoleLog.Write("ear", "● Microphone active (16 kHz mono; audio is not saved).", ConsoleColor.Red);
        var segmenter = new StreamingSpeechSegmenter(vad.SilenceFrames, vad.PaddingFrames);
        var muteGeneration = Volatile.Read(ref _muteGeneration);
        var fallbackKeys = hotkey.IsAvailable
            ? Task.CompletedTask
            : ReadMuteKeyAsync(cancellationToken);

        try
        {
            await foreach (var frame in frames.Reader.ReadAllAsync(cancellationToken))
            {
                var currentMuteGeneration = Volatile.Read(ref _muteGeneration);
                if (currentMuteGeneration != muteGeneration)
                {
                    segmenter.Reset();
                    vad.Reset();
                    muteGeneration = currentMuteGeneration;
                }
                if (_muted)
                    continue;
                if (Interlocked.Exchange(ref droppedFrames, 0) != 0)
                {
                    segmenter.Reset();
                    vad.Reset();
                    ConsoleLog.Write("ear", "Audio backlog exceeded; discarded partial segment.", ConsoleColor.Yellow);
                }

                var probability = vad.ProcessFrame(frame);
                var wasInSpeech = segmenter.IsInSpeech;
                var completed = segmenter.AddFrame(frame, probability);
                if (!wasInSpeech && segmenter.IsInSpeech)
                    ConsoleLog.Write("ear", "VAD speech detected.", ConsoleColor.Cyan);
                if (completed is not null)
                    await ProcessSegmentAsync(completed, segmenter.LastEndReason ?? "unknown",
                        processor, mouth, responseGenerator, bridgeMode,
                        cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            capture.StopRecording();
            frames.Writer.TryComplete();
        }

        await fallbackKeys;
    }

    private async Task ProcessSegmentAsync(
        float[] audio,
        string endReason,
        WhisperProcessor processor,
        MouthClient mouth,
        IResponseGenerator responseGenerator,
        bool bridgeMode,
        CancellationToken cancellationToken)
    {
        var segmentFinishedAt = Stopwatch.GetTimestamp();
        ConsoleLog.Write("ear", $"VAD segment ended ({audio.Length / 16000.0:F2} s, {endReason}).",
            ConsoleColor.Cyan);
        bool speaking;
        try
        {
            speaking = await mouth.IsSpeakingAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException ||
            !cancellationToken.IsCancellationRequested)
        {
            speaking = false;
            ConsoleLog.Write("mouth", $"Speaking status unavailable; continuing ({exception.GetType().Name}).",
                ConsoleColor.Yellow);
        }

        if (speaking)
        {
            ConsoleLog.Write("ear", "Dropped segment: mouth playback guard is active.", ConsoleColor.Yellow);
            return;
        }

        var recognitionTimer = Stopwatch.StartNew();
        var transcript = new System.Text.StringBuilder();
        await foreach (var result in processor.ProcessAsync(audio.AsMemory(), cancellationToken))
            transcript.Append(result.Text);
        recognitionTimer.Stop();

        var text = transcript.ToString().Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            ConsoleLog.Write("ear", $"No transcript; recognition {recognitionTimer.Elapsed.TotalMilliseconds:F0} ms.",
                ConsoleColor.DarkCyan);
            return;
        }

        var utterance = new Utterance
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.UtcNow,
            Direction = "ear",
            Text = text
        };
        if (!_deduplicator.TryAccept(utterance))
        {
            ConsoleLog.Write("ear", "Dropped stale or duplicate utterance.", ConsoleColor.Yellow);
            return;
        }

        ConsoleLog.Write("ear", $"Recognized ({recognitionTimer.Elapsed.TotalMilliseconds:F0} ms; id {utterance.Id}): {text}",
            ConsoleColor.Cyan);
        publishEvent(utterance);
        if (!bridgeMode)
            ConsoleLog.Event(utterance);

        var awake = WakeWordDetector.ContainsWakeWord(text);
        ConsoleLog.Write("ear", $"Wake word {(awake ? "detected" : "not detected")}.",
            awake ? ConsoleColor.Green : ConsoleColor.DarkGray);
        if (!awake)
            return;

        var responseTimer = Stopwatch.StartNew();
        Utterance response;
        try
        {
            response = await responseGenerator.GenerateAsync(utterance, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException ||
            !cancellationToken.IsCancellationRequested)
        {
            ConsoleLog.Write("response", $"Response generation failed ({exception.GetType().Name}).",
                ConsoleColor.Yellow);
            return;
        }
        responseTimer.Stop();
        if (!bridgeMode)
            ConsoleLog.Event(response);
        ConsoleLog.Write(bridgeMode ? "bridge" : "response",
            bridgeMode
                ? $"sent id {utterance.Id}; received id {response.Id}; round trip {responseTimer.Elapsed.TotalMilliseconds:F0} ms"
                : $"echo id {response.Id}; generation {responseTimer.Elapsed.TotalMilliseconds:F0} ms",
            ConsoleColor.Blue);

        MouthSpike.SpeakResponse playback;
        try
        {
            playback = await mouth.SpeakAsync(response.Id, response.Timestamp, response.Text, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException ||
            !cancellationToken.IsCancellationRequested)
        {
            ConsoleLog.Write("mouth", $"Speech request failed ({exception.GetType().Name}); listening continues.",
                ConsoleColor.Yellow);
            return;
        }
        var speechEndToPlayback = Math.Max(0,
            Stopwatch.GetElapsedTime(segmentFinishedAt).TotalMilliseconds - playback.PlaybackMs);
        ConsoleLog.Write("mouth",
            $"synthesis {playback.SynthesisMs:F0} ms; playback {playback.PlaybackMs:F0} ms; guard active; id {response.Id}",
            ConsoleColor.Magenta);
        ConsoleLog.Write("total",
            $"speech end to playback start ~{Math.Max(0, speechEndToPlayback):F0} ms " +
            $"(recognition {recognitionTimer.Elapsed.TotalMilliseconds:F0} + response {responseTimer.Elapsed.TotalMilliseconds:F0} + synthesis {playback.SynthesisMs:F0})",
            ConsoleColor.White);
    }

    private void ToggleMute()
    {
        _muted = !_muted;
        Interlocked.Increment(ref _muteGeneration);
        ConsoleLog.Write("ear", _muted ? "● Microphone muted." : "● Microphone active.",
            _muted ? ConsoleColor.DarkGray : ConsoleColor.Red);
    }

    private async Task ReadMuteKeyAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!Console.IsInputRedirected && Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.M)
                    ToggleMute();
                await Task.Delay(50, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}

public static class WakeWordDetector
{
    public static bool ContainsWakeWord(string text) =>
        text.Contains("カレナ", StringComparison.OrdinalIgnoreCase);
}

internal sealed class GlobalMuteHotkey : IDisposable
{
    private const int HotkeyId = 0x4b41;
    private const uint HotkeyMessage = 0x0312;
    private const uint QuitMessage = 0x0012;
    private const uint Modifiers = 0x0002 | 0x0004 | 0x4000;
    private const uint VirtualKeyF9 = 0x78;
    private readonly Action _toggle;
    private readonly ManualResetEventSlim _ready = new();
    private readonly Thread _thread;
    private uint _threadId;
    private bool _registered;

    public GlobalMuteHotkey(Action toggle)
    {
        _toggle = toggle;
        _thread = new Thread(MessageLoop) { IsBackground = true, Name = "Microphone mute hotkey" };
        _thread.Start();
        _ready.Wait();
    }

    public bool IsAvailable => _registered;

    public void Dispose()
    {
        if (_registered)
            PostThreadMessage(_threadId, QuitMessage, UIntPtr.Zero, IntPtr.Zero);
        if (_thread.IsAlive)
            _thread.Join(TimeSpan.FromSeconds(2));
        _ready.Dispose();
    }

    private void MessageLoop()
    {
        _threadId = GetCurrentThreadId();
        _registered = RegisterHotKey(IntPtr.Zero, HotkeyId, Modifiers, VirtualKeyF9);
        _ready.Set();
        if (!_registered)
            return;

        try
        {
            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
                if (message.MessageId == HotkeyMessage)
                    _toggle();
        }
        finally
        {
            UnregisterHotKey(IntPtr.Zero, HotkeyId);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr Window;
        public uint MessageId;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out NativeMessage message, IntPtr window, uint minimum, uint maximum);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint threadId, uint message, UIntPtr wParam, IntPtr lParam);
}

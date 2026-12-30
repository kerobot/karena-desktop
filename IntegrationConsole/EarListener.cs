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
    SpeechFilterOptions filterOptions,
    TimeSpan conversationDuration,
    bool bridgeMode)
{
    private const string InitialPrompt = "カレナ、カレナさん、カレナちゃん。";
    private readonly UtteranceDeduplicator _deduplicator = new();
    private volatile bool _muted;
    private int _muteGeneration;
    private GuardSnapshot? _lastGuard;
    private DateTimeOffset? _disconnectedAt;
    private readonly ConversationMode _conversation = new(conversationDuration,
        message => ConsoleLog.Write("conversation", message, ConsoleColor.Green));

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var conversation = _conversation;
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
            .WithPrompt(InitialPrompt + (Environment.GetEnvironmentVariable("INTEGRATION_WHISPER_PROMPT") ?? ""))
            .Build();
#pragma warning restore CS0618

        var frames = new AudioFrameBuffer();
        var pendingSamples = new List<float>(512);
        var pendingStart = DateTimeOffset.MinValue;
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
            var bufferStart = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(eventArgs.BytesRecorded / 32000.0);
            if (_muted)
            {
                pendingSamples.Clear();
                return;
            }

            for (var offset = 0; offset + 1 < eventArgs.BytesRecorded; offset += 2)
            {
                if (pendingSamples.Count == 0)
                    pendingStart = bufferStart + TimeSpan.FromSeconds(offset / 32000.0);
                pendingSamples.Add(BitConverter.ToInt16(eventArgs.Buffer, offset) / 32768f);
                if (pendingSamples.Count != 512)
                    continue;

                frames.TryWrite(new AudioFrame(pendingSamples.ToArray(), pendingStart,
                    pendingStart + TimeSpan.FromMilliseconds(32)));
                pendingSamples.Clear();
            }
        };
        capture.RecordingStopped += (_, eventArgs) =>
        {
            if (eventArgs.Exception is not null)
                ConsoleLog.Write("ear", $"Microphone stopped: {eventArgs.Exception.Message}", ConsoleColor.Red);
            frames.Complete(eventArgs.Exception);
        };

        capture.StartRecording();
        ConsoleLog.Write("ear", "● Microphone active (16 kHz mono; audio is not saved).", ConsoleColor.Red);
        var segmenter = new StreamingSpeechSegmenter(vad.SilenceFrames, vad.PaddingFrames,
            speechThreshold: filterOptions.VadThreshold);
        var segmentStart = DateTimeOffset.MinValue;
        var muteGeneration = Volatile.Read(ref _muteGeneration);
        var fallbackKeys = hotkey.IsAvailable
            ? Task.CompletedTask
            : ReadMuteKeyAsync(cancellationToken);

        try
        {
            await foreach (var frame in frames.ReadAllAsync(cancellationToken))
            {
                var currentMuteGeneration = Volatile.Read(ref _muteGeneration);
                if (currentMuteGeneration != muteGeneration)
                {
                    frames.DiscardPending();
                    frames.ConsumeOverflow();
                    segmenter.Reset();
                    vad.Reset();
                    muteGeneration = currentMuteGeneration;
                    continue;
                }
                if (_muted)
                    continue;
                if (frames.ConsumeOverflow() || DateTimeOffset.UtcNow - frame.End > TimeSpan.FromMilliseconds(250))
                {
                    frames.DiscardPending();
                    segmenter.Reset();
                    vad.Reset();
                    ConsoleLog.Write("ear", "Audio backlog exceeded; discarded stale frames and partial segment.",
                        ConsoleColor.Yellow);
                    continue;
                }

                var probability = vad.ProcessFrame(frame.Samples);
                var wasInSpeech = segmenter.IsInSpeech;
                var completed = segmenter.AddFrame(frame.Samples, probability);
                if (!wasInSpeech && segmenter.IsInSpeech)
                {
                    segmentStart = frame.Start - TimeSpan.FromMilliseconds(vad.PaddingFrames * 32);
                    ConsoleLog.Write("ear", "VAD speech detected.", ConsoleColor.Cyan);
                }
                if (completed is not null)
                {
                    try
                    {
                        await ProcessSegmentAsync(completed, segmenter.LastSpeechSamples, segmentStart, frame.End,
                            segmenter.LastEndReason ?? "unknown", processor, mouth, responseGenerator, bridgeMode,
                            cancellationToken);
                    }
                    finally
                    {
                        var discarded = frames.DiscardPending();
                        frames.ConsumeOverflow();
                        segmenter.Reset();
                        vad.Reset();
                        if (discarded > 0)
                            ConsoleLog.Write("ear", $"Discarded {discarded} buffered frames after processing.",
                                ConsoleColor.Yellow);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            capture.StopRecording();
            frames.Complete();
        }

        await fallbackKeys;
    }

    private async Task ProcessSegmentAsync(
        float[] audio,
        int speechSamples,
        DateTimeOffset start,
        DateTimeOffset end,
        string endReason,
        WhisperProcessor processor,
        MouthClient mouth,
        IResponseGenerator responseGenerator,
        bool bridgeMode,
        CancellationToken cancellationToken)
    {
        var segmentFinishedAt = Stopwatch.GetTimestamp();
        ConsoleLog.Write("ear",
            $"VAD segment ended ({audio.Length / 16000.0:F2} s; speech {speechSamples / 16000.0:F2} s; {endReason}).",
            ConsoleColor.Cyan);
        try
        {
            _lastGuard = await mouth.GetStatusAsync(cancellationToken);
            if (_lastGuard.Intervals is null || _lastGuard.HistorySince == default)
                throw new InvalidDataException("Mouth guard history is unavailable.");
            _disconnectedAt = null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException ||
            !cancellationToken.IsCancellationRequested)
        {
            ConsoleLog.Write("mouth", $"Speaking status unavailable ({exception.GetType().Name}).",
                ConsoleColor.Yellow);
            var refused = exception is HttpRequestException { InnerException: System.Net.Sockets.SocketException
                { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused } };
            if (refused)
                _disconnectedAt ??= DateTimeOffset.UtcNow;
            else
                _disconnectedAt = null;
            if (!refused || _lastGuard is null || _lastGuard.Intervals is null ||
                _lastGuard.HistorySince == default || _disconnectedAt is null ||
                !SpeechFilter.CanContinueAfterDisconnect(start, _disconnectedAt.Value, _lastGuard.ExpiresAt))
            {
                ConsoleLog.Write("ear",
                    $"Dropped segment: mouth guard status is unknown or not expired; {SegmentDetails(audio.Length, speechSamples, null)}.",
                    ConsoleColor.Yellow);
                return;
            }
        }

        if (SpeechFilter.OverlapsGuard(start, end, _lastGuard))
        {
            ConsoleLog.Write("ear",
                $"Dropped segment: overlaps mouth playback guard or guard history is unavailable; {SegmentDetails(audio.Length, speechSamples, null)}.",
                ConsoleColor.Yellow);
            return;
        }

        if (SpeechFilter.IsTooShort(speechSamples, filterOptions.MinimumSpeechMs))
        {
            ConsoleLog.Write("ear",
                $"Dropped segment: speech shorter than {filterOptions.MinimumSpeechMs} ms; {SegmentDetails(audio.Length, speechSamples, null)}.",
                ConsoleColor.Yellow);
            return;
        }

        var recognitionTimer = Stopwatch.StartNew();
        var transcript = new System.Text.StringBuilder();
        var noSpeech = false;
        float? noSpeechProbability = null;
        try
        {
            await processor.ProcessWithUtf8HandlerAsync(audio.AsMemory(), result =>
            {
                if (noSpeechProbability is null)
                    noSpeechProbability = result.NoSpeechProbability;
                else if (float.IsFinite(noSpeechProbability.Value) && !float.IsFinite(result.NoSpeechProbability))
                    noSpeechProbability = result.NoSpeechProbability;
                else if (float.IsFinite(noSpeechProbability.Value) && float.IsFinite(result.NoSpeechProbability))
                    noSpeechProbability = Math.Max(noSpeechProbability.Value, result.NoSpeechProbability);
                if (SpeechFilter.IsNoSpeech(result.NoSpeechProbability, filterOptions.NoSpeechThreshold))
                {
                    noSpeech = true;
                }
                else
                {
                    transcript.Append(System.Text.Encoding.UTF8.GetString(result.TextUtf8));
                }
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException ||
            !cancellationToken.IsCancellationRequested)
        {
            ConsoleLog.Write("ear",
                $"Dropped segment: Whisper recognition failed ({exception.GetType().Name}); {SegmentDetails(audio.Length, speechSamples, noSpeechProbability)}.",
                ConsoleColor.Yellow);
            return;
        }
        recognitionTimer.Stop();

        if (noSpeech)
        {
            ConsoleLog.Write("ear",
                $"Dropped segment: Whisper no-speech probability exceeded {filterOptions.NoSpeechThreshold:F2}; {SegmentDetails(audio.Length, speechSamples, noSpeechProbability)}.",
                ConsoleColor.Yellow);
            return;
        }
        var text = transcript.ToString().Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            ConsoleLog.Write("ear",
                $"No transcript; recognition {recognitionTimer.Elapsed.TotalMilliseconds:F0} ms; {SegmentDetails(audio.Length, speechSamples, noSpeechProbability)}.",
                ConsoleColor.DarkCyan);
            return;
        }

        if (SpeechFilter.IsShortWakeWordOnly(text, speechSamples, filterOptions.MinimumWakeOnlySpeechMs))
        {
            ConsoleLog.Write("ear",
                $"Dropped segment: wake-word-only speech shorter than {filterOptions.MinimumWakeOnlySpeechMs} ms; {SegmentDetails(audio.Length, speechSamples, noSpeechProbability)}.",
                ConsoleColor.Yellow);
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
            ConsoleLog.Write("ear",
                $"Dropped stale or duplicate utterance; {SegmentDetails(audio.Length, speechSamples, noSpeechProbability)}.",
                ConsoleColor.Yellow);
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
        if (!_conversation.ShouldRespond(awake))
            return;

        if (responseGenerator is IConversationStreamingResponseGenerator { StreamingEnabled: true } streamingGenerator)
        {
            await ProcessStreamingResponseAsync(utterance, segmentFinishedAt, recognitionTimer.Elapsed.TotalMilliseconds,
                mouth, streamingGenerator, cancellationToken);
            return;
        }
        if (responseGenerator is IStreamingResponseGenerator { StreamingEnabled: true } basicStreamingGenerator)
        {
            await ProcessStreamingResponseAsync(utterance, segmentFinishedAt,
                recognitionTimer.Elapsed.TotalMilliseconds, mouth, basicStreamingGenerator, cancellationToken);
            return;
        }

        var responseTimer = Stopwatch.StartNew();
        Utterance response;
        try
        {
            response = responseGenerator is IConversationResponseGenerator conversationGenerator
                ? await conversationGenerator.GenerateConversationAsync(utterance, (narration, _) =>
                {
                    if (!string.IsNullOrWhiteSpace(narration))
                        publishEvent(CreateEventUtterance(utterance, "narration", narration));
                    return Task.CompletedTask;
                }, cancellationToken)
                : await responseGenerator.GenerateAsync(utterance, cancellationToken);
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
            publishEvent(response);
        if (!bridgeMode)
            ConsoleLog.Event(response);
        ConsoleLog.Write(bridgeMode ? "bridge" : "response",
            bridgeMode
                ? $"sent id {utterance.Id}; received id {response.Id}; round trip {responseTimer.Elapsed.TotalMilliseconds:F0} ms"
                : $"response id {response.Id}; generation {responseTimer.Elapsed.TotalMilliseconds:F0} ms",
            ConsoleColor.Blue);

        SpeakResponse playback;
        using var monitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var monitor = MonitorPlaybackGuardAsync(mouth, monitorCancellation.Token);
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
        finally
        {
            monitorCancellation.Cancel();
            await monitor;
        }
        _conversation.ResponseCompleted();
        var speechEndToPlayback = Math.Max(0,
            Stopwatch.GetElapsedTime(segmentFinishedAt).TotalMilliseconds - playback.PlaybackMs);
        var voice = System.Text.Json.JsonSerializer.Serialize(new
        {
            mode = mouth.VoiceMode.ToString().ToLowerInvariant(),
            seed = playback.Seed,
            voiceCaption = playback.VoiceCaption,
            styleCaption = playback.StyleCaption
        });
        ConsoleLog.Write("mouth",
            $"synthesis {playback.SynthesisMs:F0} ms; playback {playback.PlaybackMs:F0} ms; voice {voice}; guard active; id {response.Id}",
            ConsoleColor.Magenta);
        ConsoleLog.Write("total",
            $"speech end to playback start ~{Math.Max(0, speechEndToPlayback):F0} ms " +
            $"(recognition {recognitionTimer.Elapsed.TotalMilliseconds:F0} + response {responseTimer.Elapsed.TotalMilliseconds:F0} + synthesis {playback.SynthesisMs:F0})",
            ConsoleColor.White);
    }

    private async Task ProcessStreamingResponseAsync(Utterance utterance, long segmentFinishedAt,
        double recognitionMilliseconds, MouthClient mouth, IStreamingResponseGenerator generator,
        CancellationToken cancellationToken)
    {
        var responseTimer = Stopwatch.StartNew();
        var sentences = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        using var monitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var monitor = MonitorPlaybackGuardAsync(mouth, monitorCancellation.Token);
        var speechEndedAt = DateTimeOffset.UtcNow - Stopwatch.GetElapsedTime(segmentFinishedAt);
        var playbackTask = mouth.SpeakStreamingAsync(utterance.Id,
            sentences.Reader.ReadAllAsync(cancellationToken), cancellationToken);
        StreamingGenerationResult generated;
        try
        {
            async Task QueueDialogueAsync(string sentence, CancellationToken token)
            {
                if (playbackTask.IsCompleted && !playbackTask.IsCompletedSuccessfully)
                    await playbackTask;
                publishEvent(CreateEventUtterance(utterance, "mouth", sentence));
                await sentences.Writer.WriteAsync(sentence, token);
            }

            if (generator is IConversationStreamingResponseGenerator conversationGenerator)
            {
                generated = await conversationGenerator.GenerateConversationStreamingAsync(utterance,
                    (narration, _) =>
                    {
                        if (!string.IsNullOrWhiteSpace(narration))
                            publishEvent(CreateEventUtterance(utterance, "narration", narration));
                        return Task.CompletedTask;
                    }, QueueDialogueAsync, cancellationToken);
            }
            else
            {
                generated = await generator.GenerateStreamingAsync(utterance, QueueDialogueAsync, cancellationToken);
            }
        }
        catch (Exception exception)
        {
            sentences.Writer.TryComplete();
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                monitorCancellation.Cancel();
                await monitor;
                try { await playbackTask; }
                catch { }
                throw;
            }
            try
            {
                await playbackTask;
            }
            catch (Exception playbackException) when (playbackException is not OperationCanceledException ||
                !cancellationToken.IsCancellationRequested)
            {
                ConsoleLog.Write("mouth", $"Speech request failed ({playbackException.GetType().Name}); listening continues.",
                    ConsoleColor.Yellow);
            }
            finally
            {
                monitorCancellation.Cancel();
                await monitor;
            }

            if (exception is StreamingGenerationException { PartialText.Length: > 0 } partial)
            {
                var partialResponse = new Utterance
                {
                    Id = utterance.Id,
                    Timestamp = DateTimeOffset.UtcNow,
                    Direction = "mouth",
                    Text = partial.PartialText
                };
                ConsoleLog.Event(partialResponse);
                ConsoleLog.Write("response",
                    $"streaming response partially generated ({partial.PartialText.Length} characters); generation {responseTimer.Elapsed.TotalMilliseconds:F0} ms",
                    ConsoleColor.Yellow);
            }
            ConsoleLog.Write("response", $"Streaming response failed ({exception.GetType().Name}).",
                ConsoleColor.Yellow);
            return;
        }

        sentences.Writer.TryComplete();
        SpeakResponse playback;
        try
        {
            playback = await playbackTask;
        }
        catch (Exception exception) when (exception is not OperationCanceledException ||
            !cancellationToken.IsCancellationRequested)
        {
            ConsoleLog.Write("mouth", $"Speech request failed ({exception.GetType().Name}); listening continues.",
                ConsoleColor.Yellow);
            return;
        }
        finally
        {
            monitorCancellation.Cancel();
            await monitor;
        }
        responseTimer.Stop();
        var firstVoiceMilliseconds = Math.Max(0, (playback.FirstPlaybackStartedAt!.Value - speechEndedAt).TotalMilliseconds);
        ConsoleLog.Event(generated.Response);
        ConsoleLog.Write("response",
            $"response id {generated.Response.Id}; generation {generated.GenerationMilliseconds:F0} ms; " +
            $"first token {generated.FirstTokenMilliseconds:F0} ms; first sentence {generated.FirstSentenceMilliseconds:F0} ms; " +
            $"first voice {firstVoiceMilliseconds:F0} ms",
            ConsoleColor.Blue);
        _conversation.ResponseCompleted();

        var voice = System.Text.Json.JsonSerializer.Serialize(new
        {
            mode = mouth.VoiceMode.ToString().ToLowerInvariant(),
            seed = playback.Seed,
            voiceCaption = playback.VoiceCaption,
            styleCaption = playback.StyleCaption
        });
        ConsoleLog.Write("mouth",
            $"synthesis {playback.SynthesisMs:F0} ms; playback {playback.PlaybackMs:F0} ms; voice {voice}; guard active; id {generated.Response.Id}",
            ConsoleColor.Magenta);
        ConsoleLog.Write("total",
            $"speech end to playback start {firstVoiceMilliseconds:F0} ms " +
            $"(recognition {recognitionMilliseconds:F0}; first sentence {generated.FirstSentenceMilliseconds:F0}; " +
            $"first token {generated.FirstTokenMilliseconds:F0}; generation {generated.GenerationMilliseconds:F0})",
            ConsoleColor.White);
    }

    private static string SegmentDetails(int audioSamples, int speechSamples, float? noSpeechProbability) =>
        $"duration {audioSamples / 16000.0:F2} s; speech {speechSamples / 16000.0:F2} s; " +
        $"no-speech {(noSpeechProbability.HasValue ? noSpeechProbability.Value.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) : "n/a")}";

    private static Utterance CreateEventUtterance(Utterance incoming, string direction, string text) => new()
    {
        Id = incoming.Id,
        Timestamp = DateTimeOffset.UtcNow,
        Direction = direction,
        Text = text
    };

    private async Task MonitorPlaybackGuardAsync(MouthClient mouth, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var snapshot = await mouth.GetStatusAsync(cancellationToken);
                if (snapshot.HistorySince != default && snapshot.Intervals is not null)
                    _lastGuard = snapshot;
                await Task.Delay(100, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or
                System.Text.Json.JsonException or TaskCanceledException)
            {
                try
                {
                    await Task.Delay(100, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }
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

    public static bool IsWakeWordOnly(string text) => SpeechFilter.IsWakeWordOnly(text);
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

using System.Diagnostics;
using System.Threading.Channels;

namespace MouthSpike;

public sealed class SpeechPlaybackQueue : IAsyncDisposable
{
    private readonly ITextToSpeechClient _ttsClient;
    private readonly IAudioPlayer _audioPlayer;
    private readonly SpeechActivityGuard _guard;
    private readonly TimeSpan _guardTail;
    private readonly Action<string> _log;
    private readonly bool _sentenceStreaming;
    private readonly Channel<QueuedSpeech> _queue = Channel.CreateUnbounded<QueuedSpeech>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _worker;
    private int _disposed;

    public SpeechPlaybackQueue(
        ITextToSpeechClient ttsClient,
        IAudioPlayer audioPlayer,
        SpeechActivityGuard guard,
        TimeSpan? guardTail = null,
        Action<string>? log = null,
        bool sentenceStreaming = true)
    {
        _ttsClient = ttsClient ?? throw new ArgumentNullException(nameof(ttsClient));
        _audioPlayer = audioPlayer ?? throw new ArgumentNullException(nameof(audioPlayer));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _log = log ?? Console.WriteLine;
        _sentenceStreaming = sentenceStreaming;
        _guardTail = guardTail ?? TimeSpan.FromMilliseconds(1500);
        if (_guardTail < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(guardTail));
        }

        _worker = ProcessQueueAsync();
    }

    public async Task EnqueueAsync(string text, CancellationToken cancellationToken = default)
    {
        await EnqueueWithTimingsAsync(text, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SpeechPlaybackTimings> EnqueueWithTimingsAsync(
        string text, CancellationToken cancellationToken = default, Guid? utteranceId = null,
        VoiceSettings? voiceSettings = null, long? acceptedAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (voiceSettings is not null && !voiceSettings.IsValid())
            throw new ArgumentException("Invalid voice settings.", nameof(voiceSettings));
        var speech = new QueuedSpeech(text, utteranceId, voiceSettings, acceptedAt ?? Stopwatch.GetTimestamp());
        await _queue.Writer.WriteAsync(speech, cancellationToken).ConfigureAwait(false);
        return await speech.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _queue.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var speech in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                var chunks = _sentenceStreaming ? SentenceSplitter.Split(speech.Text) : [speech.Text];
                var settings = _ttsClient.ResolveVoiceSettings(speech.VoiceSettings);
                Log(speech, $"chunks: {chunks.Count}");
                var first = await SynthesizeChunkAsync(speech, settings, chunks[0], 0).ConfigureAwait(false);
                var synthesisMilliseconds = first.Milliseconds;
                var playbackMilliseconds = 0.0;
                var current = first.Speech;
                _guard.BeginPlayback(_audioPlayer.GetDuration(current.Audio), _guardTail);
                try
                {
                    for (var i = 0; i < chunks.Count; i++)
                    {
                        Log(speech, "playback started");
                        if (i == 0)
                            Log(speech, $"first playback started in {Stopwatch.GetElapsedTime(speech.AcceptedAt).TotalMilliseconds:F0} ms");
                        var playback = Stopwatch.StartNew();
                        var playing = _audioPlayer.PlayAsync(current.Audio);
                        var next = i + 1 < chunks.Count
                            ? SynthesizeChunkAsync(speech, settings, chunks[i + 1], i + 1)
                            : null;
                        try
                        {
                            await playing.ConfigureAwait(false);
                        }
                        catch
                        {
                            if (next is not null)
                            {
                                try { await next.ConfigureAwait(false); }
                                catch { }
                            }
                            throw;
                        }
                        playback.Stop();
                        playbackMilliseconds += playback.Elapsed.TotalMilliseconds;
                        Log(speech, $"playback completed in {playback.Elapsed.TotalMilliseconds:F0} ms");
                        if (next is not null)
                        {
                            var result = await next.ConfigureAwait(false);
                            synthesisMilliseconds += result.Milliseconds;
                            current = result.Speech;
                            _guard.Extend(_audioPlayer.GetDuration(current.Audio));
                        }
                    }
                }
                finally
                {
                    _guard.EndPlayback();
                }
                speech.Completion.TrySetResult(new SpeechPlaybackTimings(
                    synthesisMilliseconds, playbackMilliseconds,
                    first.Speech.VoiceSettings.Seed ?? VoiceSettings.DefaultSeed,
                    first.Speech.VoiceSettings.VoiceCaption ?? VoiceSettings.DefaultVoiceCaption,
                    first.Speech.VoiceSettings.StyleCaption ?? VoiceSettings.DefaultStyleCaption));
            }
            catch (Exception exception)
            {
                Log(speech, $"speech failed ({exception.GetType().Name})");
                speech.Completion.TrySetException(exception);
            }
        }
    }

    private async Task<(SynthesizedSpeech Speech, double Milliseconds)> SynthesizeChunkAsync(
        QueuedSpeech speech, VoiceSettings settings, string text, int index)
    {
        Log(speech, $"synthesis started; chunk {index + 1}; characters {text.Length}");
        var synthesis = Stopwatch.StartNew();
        var result = await _ttsClient.SynthesizeWithVoiceAsync(text, settings).ConfigureAwait(false);
        synthesis.Stop();
        Log(speech, $"synthesis completed in {synthesis.Elapsed.TotalMilliseconds:F0} ms; chunk {index + 1}; characters {text.Length}");
        return (result, synthesis.Elapsed.TotalMilliseconds);
    }

    private void Log(QueuedSpeech speech, string message) =>
        _log(speech.UtteranceId is { } id ? $"{message}; id {id}" : message);

    private sealed class QueuedSpeech(string text, Guid? utteranceId, VoiceSettings? voiceSettings, long acceptedAt)
    {
        public string Text { get; } = text;
        public Guid? UtteranceId { get; } = utteranceId;
        public VoiceSettings? VoiceSettings { get; } = voiceSettings;
        public long AcceptedAt { get; } = acceptedAt;

        public TaskCompletionSource<SpeechPlaybackTimings> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

public sealed record SpeechPlaybackTimings(
    double SynthesisMilliseconds,
    double PlaybackMilliseconds,
    ulong Seed,
    string VoiceCaption,
    string StyleCaption);

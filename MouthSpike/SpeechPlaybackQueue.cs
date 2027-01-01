using System.Diagnostics;
using System.Text.Json;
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
    private readonly bool _tagCarryover;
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
        bool sentenceStreaming = true,
        bool tagCarryover = true)
    {
        _ttsClient = ttsClient ?? throw new ArgumentNullException(nameof(ttsClient));
        _audioPlayer = audioPlayer ?? throw new ArgumentNullException(nameof(audioPlayer));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _log = log ?? Console.WriteLine;
        _sentenceStreaming = sentenceStreaming;
        _tagCarryover = tagCarryover;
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
        var chunks = _sentenceStreaming ? SentenceSplitter.Split(text) : [text];
        return await EnqueueStreamingAsync(EnumerateChunks(chunks), cancellationToken, utteranceId,
            voiceSettings, acceptedAt, chunks.Count).ConfigureAwait(false);
    }

    public async Task<SpeechPlaybackTimings> EnqueueStreamingAsync(
        IAsyncEnumerable<string> chunks, CancellationToken cancellationToken = default, Guid? utteranceId = null,
        VoiceSettings? voiceSettings = null, long? acceptedAt = null, int? chunkCount = null)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (voiceSettings is not null && !voiceSettings.IsValid())
            throw new ArgumentException("Invalid voice settings.", nameof(voiceSettings));
        var speech = new QueuedSpeech(chunks, chunkCount, utteranceId, voiceSettings,
            acceptedAt ?? Stopwatch.GetTimestamp(), cancellationToken);
        try
        {
            await _queue.Writer.WriteAsync(speech, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            speech.PrefetchCancellation.Dispose();
            throw;
        }
        return await speech.Completion.Task.ConfigureAwait(false);
    }

    private static async IAsyncEnumerable<string> EnumerateChunks(IReadOnlyList<string> chunks)
    {
        foreach (var chunk in chunks)
            yield return chunk;
        await Task.CompletedTask;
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
                await using var chunks = speech.Chunks.GetAsyncEnumerator(speech.CancellationToken);
                var settings = _ttsClient.ResolveVoiceSettings(speech.VoiceSettings);
                var tagCarryover = _tagCarryover ? new SentenceTagCarryover() : null;
                Log(speech, $"chunks: {speech.ChunkCount?.ToString() ?? "streaming"}");
                if (!await MoveNextSpeakableAsync(chunks).ConfigureAwait(false))
                    throw new InvalidDataException("The speech stream was empty.");
                var first = await SynthesizeChunkAsync(speech, settings,
                    tagCarryover?.Apply(chunks.Current) ?? chunks.Current, 0).ConfigureAwait(false);
                var synthesisMilliseconds = first.Milliseconds;
                var playbackMilliseconds = 0.0;
                var current = first.Speech;
                DateTimeOffset? firstPlaybackStartedAt = null;
                _guard.BeginPlayback(_audioPlayer.GetDuration(current.Audio), _guardTail);
                try
                {
                    for (var i = 0; ; i++)
                    {
                        var playback = Stopwatch.StartNew();
                        var playing = _audioPlayer.PlayAsync(current.Audio, startedAt =>
                        {
                            firstPlaybackStartedAt ??= startedAt;
                            Log(speech, "playback started");
                            if (i == 0)
                                Log(speech, $"first playback started in {Stopwatch.GetElapsedTime(speech.AcceptedAt).TotalMilliseconds:F0} ms");
                        }, _guard.SetPlaybackLevel);
                        var next = PrefetchAsync(i + 1);
                        try
                        {
                            await playing.ConfigureAwait(false);
                        }
                        catch
                        {
                            speech.PrefetchCancellation.Cancel();
                            try { await next.ConfigureAwait(false); }
                            catch { }
                            throw;
                        }
                        playback.Stop();
                        playbackMilliseconds += playback.Elapsed.TotalMilliseconds;
                        Log(speech, $"playback completed in {playback.Elapsed.TotalMilliseconds:F0} ms");
                        var result = await next.ConfigureAwait(false);
                        if (result is null)
                            break;
                        synthesisMilliseconds += result.Value.Milliseconds;
                        current = result.Value.Speech;
                        _guard.Extend(_audioPlayer.GetDuration(current.Audio));
                    }

                    async Task<(SynthesizedSpeech Speech, double Milliseconds)?> PrefetchAsync(int index) =>
                        await MoveNextSpeakableAsync(chunks).ConfigureAwait(false)
                            ? await SynthesizeChunkAsync(speech, settings,
                                tagCarryover?.Apply(chunks.Current) ?? chunks.Current, index).ConfigureAwait(false)
                            : null;
                }
                finally
                {
                    _guard.EndPlayback();
                }
                speech.Completion.TrySetResult(new SpeechPlaybackTimings(
                    synthesisMilliseconds, playbackMilliseconds,
                    first.Speech.VoiceSettings.Seed ?? VoiceSettings.DefaultSeed,
                    first.Speech.VoiceSettings.VoiceCaption ?? VoiceSettings.DefaultVoiceCaption,
                    first.Speech.VoiceSettings.StyleCaption ?? VoiceSettings.DefaultStyleCaption,
                    firstPlaybackStartedAt));
            }
            catch (Exception exception)
            {
                Log(speech, $"speech failed ({exception.GetType().Name})");
                speech.Completion.TrySetException(exception);
            }
            finally
            {
                speech.PrefetchCancellation.Dispose();
            }
        }
    }

    private static async Task<bool> MoveNextSpeakableAsync(IAsyncEnumerator<string> chunks)
    {
        while (await chunks.MoveNextAsync().ConfigureAwait(false))
            if (SentenceSplitter.ContainsSpeakableText(chunks.Current))
                return true;
        return false;
    }

    private async Task<(SynthesizedSpeech Speech, double Milliseconds)> SynthesizeChunkAsync(
        QueuedSpeech speech, VoiceSettings settings, string text, int index)
    {
        Log(speech, $"synthesis started; chunk {index + 1}; characters {text.Length}");
        var synthesis = Stopwatch.StartNew();
        var result = await _ttsClient.SynthesizeWithVoiceAsync(text, settings, speech.CancellationToken).ConfigureAwait(false);
        synthesis.Stop();
        Log(speech, $"synthesis input {JsonSerializer.Serialize(new { text, styleCaption = result.VoiceSettings.StyleCaption })}");
        Log(speech, $"synthesis completed in {synthesis.Elapsed.TotalMilliseconds:F0} ms; chunk {index + 1}; characters {text.Length}");
        return (result, synthesis.Elapsed.TotalMilliseconds);
    }

    private void Log(QueuedSpeech speech, string message) =>
        _log(speech.UtteranceId is { } id ? $"{message}; id {id}" : message);

    private sealed class QueuedSpeech(IAsyncEnumerable<string> chunks, int? chunkCount, Guid? utteranceId,
        VoiceSettings? voiceSettings, long acceptedAt, CancellationToken cancellationToken)
    {
        public IAsyncEnumerable<string> Chunks { get; } = chunks;
        public int? ChunkCount { get; } = chunkCount;
        public CancellationTokenSource PrefetchCancellation { get; } =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        public CancellationToken CancellationToken => PrefetchCancellation.Token;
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
    string StyleCaption,
    DateTimeOffset? FirstPlaybackStartedAt = null);

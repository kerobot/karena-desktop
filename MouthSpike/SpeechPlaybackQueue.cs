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
    private readonly Channel<QueuedSpeech> _queue = Channel.CreateUnbounded<QueuedSpeech>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _worker;
    private int _disposed;

    public SpeechPlaybackQueue(
        ITextToSpeechClient ttsClient,
        IAudioPlayer audioPlayer,
        SpeechActivityGuard guard,
        TimeSpan? guardTail = null,
        Action<string>? log = null)
    {
        _ttsClient = ttsClient ?? throw new ArgumentNullException(nameof(ttsClient));
        _audioPlayer = audioPlayer ?? throw new ArgumentNullException(nameof(audioPlayer));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _log = log ?? Console.WriteLine;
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
        VoiceSettings? voiceSettings = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (voiceSettings is not null && !voiceSettings.IsValid())
            throw new ArgumentException("Invalid voice settings.", nameof(voiceSettings));
        var speech = new QueuedSpeech(text, utteranceId, voiceSettings);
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
                Log(speech, "synthesis started");
                var synthesis = Stopwatch.StartNew();
                var synthesisResult = await _ttsClient.SynthesizeWithVoiceAsync(
                    speech.Text, speech.VoiceSettings).ConfigureAwait(false);
                synthesis.Stop();
                Log(speech, $"synthesis completed in {synthesis.Elapsed.TotalMilliseconds:F0} ms");
                var duration = _audioPlayer.GetDuration(synthesisResult.Audio);
                _guard.BeginPlayback(duration, _guardTail);
                Log(speech, "playback started");
                var playback = Stopwatch.StartNew();
                try
                {
                    await _audioPlayer.PlayAsync(synthesisResult.Audio).ConfigureAwait(false);
                }
                finally
                {
                    _guard.EndPlayback();
                }
                playback.Stop();
                Log(speech, $"playback completed in {playback.Elapsed.TotalMilliseconds:F0} ms");
                speech.Completion.TrySetResult(new SpeechPlaybackTimings(
                    synthesis.Elapsed.TotalMilliseconds, playback.Elapsed.TotalMilliseconds,
                    synthesisResult.VoiceSettings.Seed ?? VoiceSettings.CreateRandomSeed(),
                    synthesisResult.VoiceSettings.VoiceCaption ?? VoiceSettings.DefaultVoiceCaption,
                    synthesisResult.VoiceSettings.StyleCaption ?? VoiceSettings.DefaultStyleCaption));
            }
            catch (Exception exception)
            {
                speech.Completion.TrySetException(exception);
            }
        }
    }

    private void Log(QueuedSpeech speech, string message) =>
        _log(speech.UtteranceId is { } id ? $"{message}; id {id}" : message);

    private sealed class QueuedSpeech(string text, Guid? utteranceId, VoiceSettings? voiceSettings)
    {
        public string Text { get; } = text;
        public Guid? UtteranceId { get; } = utteranceId;
        public VoiceSettings? VoiceSettings { get; } = voiceSettings;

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

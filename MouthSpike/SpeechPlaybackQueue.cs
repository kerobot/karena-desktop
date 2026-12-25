using System.Threading.Channels;

namespace MouthSpike;

public sealed class SpeechPlaybackQueue : IAsyncDisposable
{
    private readonly ITextToSpeechClient _ttsClient;
    private readonly IAudioPlayer _audioPlayer;
    private readonly SpeechActivityGuard _guard;
    private readonly TimeSpan _guardTail;
    private readonly Channel<QueuedSpeech> _queue = Channel.CreateUnbounded<QueuedSpeech>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _worker;
    private int _disposed;

    public SpeechPlaybackQueue(
        ITextToSpeechClient ttsClient,
        IAudioPlayer audioPlayer,
        SpeechActivityGuard guard,
        TimeSpan? guardTail = null)
    {
        _ttsClient = ttsClient ?? throw new ArgumentNullException(nameof(ttsClient));
        _audioPlayer = audioPlayer ?? throw new ArgumentNullException(nameof(audioPlayer));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _guardTail = guardTail ?? TimeSpan.FromMilliseconds(500);
        if (_guardTail < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(guardTail));
        }

        _worker = ProcessQueueAsync();
    }

    public async Task EnqueueAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var speech = new QueuedSpeech(text);
        await _queue.Writer.WriteAsync(speech, cancellationToken).ConfigureAwait(false);
        await speech.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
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
                var audio = await _ttsClient.SynthesizeAsync(speech.Text).ConfigureAwait(false);
                var duration = _audioPlayer.GetDuration(audio);
                _guard.Extend(duration + _guardTail);
                await _audioPlayer.PlayAsync(audio).ConfigureAwait(false);
                speech.Completion.TrySetResult();
            }
            catch (Exception exception)
            {
                speech.Completion.TrySetException(exception);
            }
        }
    }

    private sealed class QueuedSpeech(string text)
    {
        public string Text { get; } = text;

        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

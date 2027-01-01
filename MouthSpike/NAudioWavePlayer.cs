using NAudio.Wave;

namespace MouthSpike;

public interface IAudioPlayer
{
    TimeSpan GetDuration(ReadOnlyMemory<byte> wavAudio);

    Task PlayAsync(ReadOnlyMemory<byte> wavAudio, CancellationToken cancellationToken = default);

    Task PlayAsync(ReadOnlyMemory<byte> wavAudio, Action<DateTimeOffset> onStarted,
        CancellationToken cancellationToken = default)
    {
        onStarted(DateTimeOffset.UtcNow);
        return PlayAsync(wavAudio, cancellationToken);
    }

    Task PlayAsync(ReadOnlyMemory<byte> wavAudio, Action<DateTimeOffset> onStarted,
        Action<float> onLevel, CancellationToken cancellationToken = default) =>
        PlayAsync(wavAudio, onStarted, cancellationToken);
}

public sealed class NAudioWavePlayer : IAudioPlayer
{
    public TimeSpan GetDuration(ReadOnlyMemory<byte> wavAudio)
    {
        using var stream = new MemoryStream(wavAudio.ToArray(), writable: false);
        using var reader = new WaveFileReader(stream);
        return reader.TotalTime;
    }

    public Task PlayAsync(ReadOnlyMemory<byte> wavAudio, CancellationToken cancellationToken = default) =>
        PlayAsync(wavAudio, _ => { }, cancellationToken);

    public async Task PlayAsync(ReadOnlyMemory<byte> wavAudio, Action<DateTimeOffset> onStarted,
        CancellationToken cancellationToken = default)
        => await PlayAsync(wavAudio, onStarted, _ => { }, cancellationToken).ConfigureAwait(false);

    public async Task PlayAsync(ReadOnlyMemory<byte> wavAudio, Action<DateTimeOffset> onStarted,
        Action<float> onLevel, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var stream = new MemoryStream(wavAudio.ToArray(), writable: false);
        using var reader = new WaveFileReader(stream);
        using var output = new WaveOutEvent();
        var completion = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, eventArgs) => completion.TrySetResult(eventArgs.Exception);
        output.Init(new PlaybackLevelSampleProvider(reader.ToSampleProvider(), onLevel));
        output.Play();
        onStarted(DateTimeOffset.UtcNow);

        using var registration = cancellationToken.Register(output.Stop);
        var error = await completion.Task.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (error is not null)
        {
            throw error;
        }
    }

    private sealed class PlaybackLevelSampleProvider(ISampleProvider source, Action<float> onLevel) : ISampleProvider
    {
        private readonly PlaybackLevelTracker _tracker = new();

        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var samplesRead = source.Read(buffer, offset, count);
            if (samplesRead == 0)
            {
                onLevel(0);
                return 0;
            }

            var now = DateTimeOffset.UtcNow;
            _tracker.AddSamples(buffer.AsSpan(offset, samplesRead), now);
            onLevel(_tracker.GetLevel(now));
            return samplesRead;
        }
    }
}

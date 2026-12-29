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
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var stream = new MemoryStream(wavAudio.ToArray(), writable: false);
        using var reader = new WaveFileReader(stream);
        using var output = new WaveOutEvent();
        var completion = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, eventArgs) => completion.TrySetResult(eventArgs.Exception);
        output.Init(reader);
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
}

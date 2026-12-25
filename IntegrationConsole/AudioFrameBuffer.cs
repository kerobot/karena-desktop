using System.Threading.Channels;

namespace IntegrationConsole;

public sealed record AudioFrame(float[] Samples, DateTimeOffset Start, DateTimeOffset End);

public sealed class AudioFrameBuffer
{
    private readonly Channel<AudioFrame> _frames;
    private int _overflowed;

    public AudioFrameBuffer(int capacity = 32)
    {
        _frames = Channel.CreateBounded<AudioFrame>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    public bool TryWrite(AudioFrame frame)
    {
        if (_frames.Writer.TryWrite(frame)) return true;
        Interlocked.Exchange(ref _overflowed, 1);
        return false;
    }

    public IAsyncEnumerable<AudioFrame> ReadAllAsync(CancellationToken cancellationToken) =>
        _frames.Reader.ReadAllAsync(cancellationToken);

    public bool ConsumeOverflow() => Interlocked.Exchange(ref _overflowed, 0) != 0;

    public int DiscardPending()
    {
        var discarded = 0;
        while (_frames.Reader.TryRead(out _)) discarded++;
        return discarded;
    }

    public void Complete(Exception? error = null) => _frames.Writer.TryComplete(error);
}

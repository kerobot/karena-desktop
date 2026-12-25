using System.Text;

namespace Bridge;

public sealed class Utf8LineTransport : IUtteranceTransport, IDisposable
{
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;

    public Utf8LineTransport(Stream input, Stream output)
    {
        var encoding = new UTF8Encoding(false, true);
        _reader = new StreamReader(input, encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        _writer = new StreamWriter(output, encoding, leaveOpen: true) { NewLine = "\n" };
    }

    public ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
        _reader.ReadLineAsync(cancellationToken);

    public async ValueTask WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        await _writer.WriteLineAsync(line.AsMemory(), cancellationToken);
        await _writer.FlushAsync(cancellationToken);
    }

    public void Dispose()
    {
        _reader.Dispose();
        _writer.Dispose();
    }
}

namespace Bridge;

public interface IUtteranceTransport
{
    ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken);
    ValueTask WriteLineAsync(string line, CancellationToken cancellationToken);
}

using Bridge;

namespace IntegrationConsole;

public interface IResponseGenerator
{
    Task<Utterance> GenerateAsync(Utterance incoming, CancellationToken cancellationToken);
}

public sealed class EchoResponseGenerator : IResponseGenerator
{
    public Task<Utterance> GenerateAsync(Utterance incoming, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new Utterance
        {
            Id = incoming.Id,
            Timestamp = DateTimeOffset.UtcNow,
            Direction = "mouth",
            Text = incoming.Text
        });
    }
}

public sealed class BridgeResponseGenerator(BridgeSession session) : IResponseGenerator
{
    public async Task<Utterance> GenerateAsync(Utterance incoming, CancellationToken cancellationToken)
    {
        await session.SendAsync(incoming, cancellationToken);
        var response = await session.ReceiveAsync(cancellationToken)
            ?? throw new EndOfStreamException("The bridge closed before returning a response.");
        if (response.Id != incoming.Id)
            throw new InvalidDataException("The bridge returned a mismatched utterance ID.");
        return response;
    }
}

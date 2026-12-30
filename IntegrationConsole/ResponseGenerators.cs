using Bridge;

namespace IntegrationConsole;

public interface IResponseGenerator
{
    Task<Utterance> GenerateAsync(Utterance incoming, CancellationToken cancellationToken);
}

public interface IStreamingResponseGenerator : IResponseGenerator
{
    bool StreamingEnabled { get; }
    Task<StreamingGenerationResult> GenerateStreamingAsync(
        Utterance incoming, Func<string, CancellationToken, Task> onSentence, CancellationToken cancellationToken);
}

public interface IConversationResponseGenerator : IResponseGenerator
{
    Task<Utterance> GenerateConversationAsync(Utterance incoming,
        Func<string, CancellationToken, Task> onNarration, CancellationToken cancellationToken);
}

public interface IConversationStreamingResponseGenerator : IStreamingResponseGenerator,
    IConversationResponseGenerator
{
    Task<StreamingGenerationResult> GenerateConversationStreamingAsync(
        Utterance incoming, Func<string, CancellationToken, Task> onNarration,
        Func<string, CancellationToken, Task> onSentence, CancellationToken cancellationToken);
}

public interface IMemoryResettable
{
    Task ResetMemoryAsync(CancellationToken cancellationToken);
}

public sealed record StreamingGenerationResult(Utterance Response, double FirstTokenMilliseconds,
    double FirstSentenceMilliseconds, double GenerationMilliseconds);

public sealed class StreamingGenerationException(string message, string partialText, Exception innerException)
    : Exception(message, innerException)
{
    public string PartialText { get; } = partialText;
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
        return await session.ReceiveAsync(cancellationToken)
            ?? throw new EndOfStreamException("The bridge closed before returning a response.");
    }
}

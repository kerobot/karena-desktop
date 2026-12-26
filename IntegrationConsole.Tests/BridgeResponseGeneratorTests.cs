using System.Text.Json;
using Bridge;
using IntegrationConsole;

namespace IntegrationConsole.Tests;

public sealed class BridgeResponseGeneratorTests
{
    [Fact]
    public async Task RejectsReplyForDifferentUtterance()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(directory);
        var request = NewUtterance();
        var response = NewUtterance() with { Direction = "mouth" };
        var line = JsonSerializer.Serialize(response);
        using var session = new BridgeSession(Path.Combine(directory, "bridge.lock"),
            new IncomingTransport(line), "mouth");
        var generator = new BridgeResponseGenerator(session);

        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                generator.GenerateAsync(request, CancellationToken.None));
        }
        finally
        {
            session.Dispose();
            Directory.Delete(directory, true);
        }
    }

    private static Utterance NewUtterance() => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = DateTimeOffset.UtcNow,
        Direction = "ear",
        Text = "こんにちは"
    };

    private sealed class IncomingTransport(string line) : IUtteranceTransport
    {
        private bool _read;
        public ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            if (_read)
                return ValueTask.FromResult<string?>(null);
            _read = true;
            return ValueTask.FromResult<string?>(line);
        }
        public ValueTask WriteLineAsync(string value, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}

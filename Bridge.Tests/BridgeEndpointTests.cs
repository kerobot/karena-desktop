using System.Text.Json;
using Bridge;

namespace Bridge.Tests;

public sealed class BridgeEndpointTests
{
    [Fact]
    public async Task ProcessesFreshUniqueRequestsSequentiallyAndReturnsCorrelatedReplies()
    {
        var now = DateTimeOffset.UtcNow;
        var request = new Utterance
        {
            Id = Guid.NewGuid(),
            Timestamp = now,
            Direction = "ear",
            Text = "カレナ、こんにちは"
        };
        var transport = new EndpointTransport(
            JsonSerializer.Serialize(request),
            JsonSerializer.Serialize(request),
            JsonSerializer.Serialize(request with { Id = Guid.NewGuid(), Timestamp = now.AddMinutes(-2) }));
        using var session = new BridgeSession(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()),
            transport, "ear");
        var handled = new List<Guid>();

        await BridgeEndpoint.RunAsync(session, (incoming, _) =>
        {
            handled.Add(incoming.Id);
            return Task.FromResult($"返事: {incoming.Text}");
        });

        Assert.Equal(new[] { request.Id }, handled);
        var response = JsonSerializer.Deserialize<Utterance>(Assert.Single(transport.Written));
        Assert.Equal(request.Id, response!.Id);
        Assert.Equal("mouth", response.Direction);
        Assert.Equal("返事: カレナ、こんにちは", response.Text);
    }

    [Fact]
    public async Task RejectsEmptyHookResponse()
    {
        var request = new Utterance
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.UtcNow,
            Direction = "ear",
            Text = "こんにちは"
        };
        using var session = new BridgeSession(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()),
            new EndpointTransport(JsonSerializer.Serialize(request)), "ear");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BridgeEndpoint.RunAsync(session, (_, _) => Task.FromResult(" ")));
    }

    private sealed class EndpointTransport(params string[] incoming) : IUtteranceTransport
    {
        private readonly Queue<string> _incoming = new(incoming);
        public List<string> Written { get; } = [];

        public ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(_incoming.TryDequeue(out var line) ? line : null);

        public ValueTask WriteLineAsync(string line, CancellationToken cancellationToken)
        {
            Written.Add(line);
            return ValueTask.CompletedTask;
        }
    }
}

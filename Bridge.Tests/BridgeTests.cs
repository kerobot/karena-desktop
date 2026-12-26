using System.Text;
using System.Text.Json;
using Bridge;

namespace Bridge.Tests;

public sealed class BridgeTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private string LockPath => Path.Combine(_directory, "bridge.lock");

    public BridgeTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task Utf8StreamsRoundTripJapaneseAndEscapedNewlines()
    {
        using var wire = new MemoryStream();
        using var senderTransport = new Utf8LineTransport(Stream.Null, wire);
        using var sender = new BridgeSession(LockPath, senderTransport, "mouth", new Clock(Now));
        var metadata = JsonSerializer.SerializeToElement(new { expression = "笑顔", caption = "おはよう" });
        var message = Message(Now) with { Text = "カレナ、こんにちは\n元気？", Metadata = metadata };
        await sender.SendAsync(message);
        var bytes = wire.ToArray();
        Assert.Equal(1, bytes.Count(b => b == (byte)'\n'));
        Assert.False(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.All(bytes, value => Assert.InRange(value, (byte)0, (byte)127));
        Assert.Contains(@"\u30AB\u30EC\u30CA", Encoding.UTF8.GetString(bytes));

        using var receiverTransport = new Utf8LineTransport(new MemoryStream(bytes), Stream.Null);
        using var receiver = new BridgeSession(Path.Combine(_directory, "receiver.lock"), receiverTransport, "ear", new Clock(Now));
        var result = await receiver.ReceiveAsync();
        Assert.NotNull(result);
        Assert.Equal(message.Text, result.Text);
        Assert.Equal("笑顔", result.Metadata!.Value.GetProperty("expression").GetString());
        Assert.Null(await receiver.ReceiveAsync());
    }

    [Fact]
    public async Task AcceptsBoundaryAndDropsStaleDuplicateWrongDirectionAndInvalidLines()
    {
        var id = Guid.NewGuid();
        var valid = Message(Now.AddSeconds(-60)) with { Id = id };
        var lines = new[]
        {
            "not json",
            JsonSerializer.Serialize(Message(Now.AddSeconds(-60).AddTicks(-1))),
            JsonSerializer.Serialize(Message(Now.AddSeconds(60).AddTicks(1))),
            JsonSerializer.Serialize(Message(Now) with { Direction = "mouth" }),
            JsonSerializer.Serialize(valid),
            JsonSerializer.Serialize(valid),
            JsonSerializer.Serialize(Message(Now.AddSeconds(60)))
        };
        var transport = new FakeTransport(lines);
        using var session = new BridgeSession(LockPath, transport, "ear", new Clock(Now));
        Assert.Equal(id, (await session.ReceiveAsync())!.Id);
        Assert.Equal(Now.AddSeconds(60), (await session.ReceiveAsync())!.Timestamp);
        Assert.Null(await session.ReceiveAsync());
    }

    [Fact]
    public async Task ValidatesRequiredFieldsTimestampOffsetAndUniqueProperties()
    {
        var id = Guid.NewGuid();
        var transport = new FakeTransport(new[]
        {
            $$"""{"id":"{{id}}","timestamp":"2026-01-01T00:00:00","direction":"ear","text":"x"}""",
            $$"""{"id":"{{id}}","timestamp":"2026-01-01T00:00:00Z","direction":"ear"}""",
            $$"""{"id":"{{id}}","timestamp":"2026-01-01T00:00:00Z","direction":"ear","text":"x","text":"y"}""",
            $$"""{"id":"{{id}}","timestamp":"2026-01-01T00:00:00Z","direction":"ear","text":"x","metadata":[]}""",
            $$"""{"id":"{{id}}","timestamp":"2026-01-01T09:00:00+09:00","direction":"ear","text":"日本語"}"""
        });
        using var session = new BridgeSession(LockPath, transport, "ear", new Clock(Now));
        Assert.Equal("日本語", (await session.ReceiveAsync())!.Text);
        Assert.Null(await session.ReceiveAsync());
    }

    [Fact]
    public async Task LockExcludesSecondInstanceAndDisposedSessionCannotDeliver()
    {
        var line = JsonSerializer.Serialize(Message(Now));
        using var first = new BridgeSession(LockPath, new FakeTransport(new[] { line }), "ear", new Clock(Now));
        Assert.Throws<IOException>(() => new BridgeSession(LockPath, new FakeTransport(new[] { line }), "ear"));
        Assert.NotNull(await first.ReceiveAsync());
        first.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await first.ReceiveAsync());
        using var second = new BridgeSession(LockPath, new FakeTransport(Array.Empty<string>()), "ear");
    }

    [Fact]
    public async Task CancellationMustFinishBeforeReleasingInstanceLock()
    {
        using var cancellation = new CancellationTokenSource();
        using var session = new BridgeSession(LockPath, new WaitingTransport(), "ear");
        var pending = session.ReceiveAsync(cancellation.Token).AsTask();
        Assert.Throws<InvalidOperationException>(session.Dispose);
        Assert.Throws<IOException>(() => new BridgeSession(LockPath, new FakeTransport(Array.Empty<string>()), "ear"));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task InvalidUtf8IsNotSilentlyDecoded()
    {
        using var transport = new Utf8LineTransport(new MemoryStream(new byte[] { 0xff, 0x0a }), Stream.Null);
        using var session = new BridgeSession(LockPath, transport, "ear");
        await Assert.ThrowsAsync<DecoderFallbackException>(async () => await session.ReceiveAsync());
    }

    [Fact]
    public async Task SendRejectsInvalidOrIncomingDirection()
    {
        var transport = new FakeTransport(Array.Empty<string>());
        using var session = new BridgeSession(LockPath, transport, "ear", new Clock(Now));
        await Assert.ThrowsAsync<ArgumentException>(async () => await session.SendAsync(Message(Now)));
        await Assert.ThrowsAsync<ArgumentException>(async () => await session.SendAsync(Message(Now) with { Direction = "mouth", Id = Guid.Empty }));
        await session.SendAsync(Message(Now) with { Direction = "mouth" });
        Assert.Single(transport.Written);
    }

    public void Dispose() => Directory.Delete(_directory, true);

    private static Utterance Message(DateTimeOffset timestamp) =>
        new() { Id = Guid.NewGuid(), Timestamp = timestamp, Direction = "ear", Text = "こんにちは" };

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeTransport(IEnumerable<string> lines) : IUtteranceTransport
    {
        private readonly Queue<string> _lines = new(lines);
        public List<string> Written { get; } = new();
        public ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(_lines.TryDequeue(out var line) ? line : null);
        public ValueTask WriteLineAsync(string line, CancellationToken cancellationToken)
        {
            Written.Add(line);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class WaitingTransport : IUtteranceTransport
    {
        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        }
        public ValueTask WriteLineAsync(string line, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}

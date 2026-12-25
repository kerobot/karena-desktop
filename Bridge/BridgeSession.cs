using System.Text.Json;

namespace Bridge;

public sealed class BridgeSession : IDisposable
{
    private static readonly TimeSpan Freshness = TimeSpan.FromSeconds(60);
    private readonly FileStream _instanceLock;
    private readonly IUtteranceTransport _transport;
    private readonly TimeProvider _clock;
    private readonly string _incomingDirection;
    private readonly Dictionary<Guid, DateTimeOffset> _seen = new();
    private readonly SemaphoreSlim _readLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _lifecycle = new();
    private int _activeOperations;
    private bool _disposed;

    public BridgeSession(string lockPath, IUtteranceTransport transport, string incomingDirection,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (incomingDirection is not ("ear" or "mouth"))
            throw new ArgumentException("Direction must be ear or mouth.", nameof(incomingDirection));

        _instanceLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        _transport = transport;
        _incomingDirection = incomingDirection;
        _clock = clock ?? TimeProvider.System;
    }

    public async ValueTask SendAsync(Utterance utterance, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(utterance);
        if (!IsValid(utterance) || utterance.Direction == _incomingDirection)
            throw new ArgumentException("Invalid outgoing utterance.", nameof(utterance));

        Enter();
        try
        {
            var line = JsonSerializer.Serialize(utterance);
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                await _transport.WriteLineAsync(line, cancellationToken);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        finally
        {
            Exit();
        }
    }

    public async ValueTask<Utterance?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        Enter();
        try
        {
            await _readLock.WaitAsync(cancellationToken);
            try
            {
                while (await _transport.ReadLineAsync(cancellationToken) is { } line)
                {
                    var utterance = Parse(line);
                    var now = _clock.GetUtcNow();
                    if (utterance is null || !IsValid(utterance) ||
                        utterance.Direction != _incomingDirection ||
                        now - utterance.Timestamp > Freshness || utterance.Timestamp - now > Freshness)
                        continue;

                    foreach (var id in _seen.Where(pair => now - pair.Value > Freshness).Select(pair => pair.Key).ToArray())
                        _seen.Remove(id);
                    if (_seen.TryAdd(utterance.Id, utterance.Timestamp))
                        return utterance;
                }
                return null;
            }
            finally
            {
                _readLock.Release();
            }
        }
        finally
        {
            Exit();
        }
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed)
                return;
            if (_activeOperations != 0)
                throw new InvalidOperationException("Stop all bridge operations before disposing the session.");
            _disposed = true;
            _instanceLock.Dispose();
        }
    }

    private void Enter()
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeOperations++;
        }
    }

    private void Exit()
    {
        lock (_lifecycle)
            _activeOperations--;
    }

    private static bool IsValid(Utterance utterance) =>
        utterance.Id != Guid.Empty && utterance.Timestamp != default &&
        utterance.Direction is "ear" or "mouth" && !string.IsNullOrWhiteSpace(utterance.Text) &&
        (utterance.Metadata is null || utterance.Metadata.Value.ValueKind == JsonValueKind.Object);

    private static Utterance? Parse(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
                if (!names.Add(property.Name))
                    return null;
            if (!document.RootElement.TryGetProperty("timestamp", out var timestamp) ||
                timestamp.ValueKind != JsonValueKind.String)
                return null;
            var value = timestamp.GetString()!;
            if (!value.EndsWith('Z') &&
                !(value.Length >= 6 && (value[^6] is '+' or '-') && value[^3] == ':'))
                return null;
            return JsonSerializer.Deserialize<Utterance>(line);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

using Bridge;

namespace IntegrationConsole;

public sealed class UtteranceDeduplicator(TimeSpan? freshness = null, TimeProvider? clock = null)
{
    private readonly TimeSpan _freshness = freshness ?? TimeSpan.FromSeconds(60);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<Guid, DateTimeOffset> _seen = [];

    public bool TryAccept(Utterance utterance)
    {
        ArgumentNullException.ThrowIfNull(utterance);
        var now = _clock.GetUtcNow();
        if (utterance.Id == Guid.Empty || utterance.Timestamp == default ||
            string.IsNullOrWhiteSpace(utterance.Text) || utterance.Direction != "ear" ||
            now - utterance.Timestamp > _freshness || utterance.Timestamp - now > _freshness)
            return false;

        foreach (var id in _seen.Where(entry => now - entry.Value > _freshness).Select(entry => entry.Key).ToArray())
            _seen.Remove(id);
        return _seen.TryAdd(utterance.Id, utterance.Timestamp);
    }
}

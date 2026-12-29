namespace MouthSpike;

internal sealed class SentenceTagCarryover
{
    private static readonly string[] StyleTags = ["<bright>", "<soft>", "<shy>", "<flustered>", "<whisper>"];
    private readonly List<string> _leadingTags = [];
    private bool _first = true;
    private bool _whisperClosed;

    public string Apply(string text)
    {
        if (_first)
        {
            _first = false;
            var remaining = text.AsSpan().TrimStart();
            while (true)
            {
                var tag = FindStyleTag(remaining);
                if (tag is null)
                    break;
                if (!_leadingTags.Contains(tag))
                    _leadingTags.Add(tag);
                remaining = remaining[tag.Length..].TrimStart();
            }
            _whisperClosed = text.Contains("</whisper>", StringComparison.Ordinal);
            return text;
        }

        var prefix = text.AsSpan().TrimStart();
        if (FindStyleTag(prefix) is not null)
        {
            _whisperClosed |= text.Contains("</whisper>", StringComparison.Ordinal);
            return text;
        }

        var limit = text.Length <= 10 ? 1 : 2;
        var tags = _leadingTags.TakeLast(limit).ToArray();
        var hasWhisper = tags.Contains("<whisper>");
        var closesWhisper = text.Contains("</whisper>", StringComparison.Ordinal);
        var suffix = hasWhisper && _whisperClosed && !closesWhisper ? "</whisper>" : "";
        if (hasWhisper && !_whisperClosed &&
            text.AsSpan().TrimStart().StartsWith("</whisper>", StringComparison.Ordinal))
        {
            var closingEnd = text.IndexOf("</whisper>", StringComparison.Ordinal) + "</whisper>".Length;
            text = text.Insert(closingEnd, "<whisper>");
            suffix = "</whisper>";
        }
        _whisperClosed |= closesWhisper;
        return string.Concat(tags) + text + suffix;
    }

    private static string? FindStyleTag(ReadOnlySpan<char> text)
    {
        foreach (var tag in StyleTags)
            if (text.StartsWith(tag, StringComparison.Ordinal))
                return tag;
        return null;
    }
}

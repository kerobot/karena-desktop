namespace MouthSpike;

public static class SentenceSplitter
{
    public static IReadOnlyList<string> Split(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var chunks = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('。' or '．' or '.' or '！' or '？' or '!' or '?' or '\n' or '\r'))
                continue;

            if (i + 1 < text.Length && text[i] == '\r' && text[i + 1] == '\n')
                i++;
            if (text.AsSpan(start, i + 1 - start).Trim().Length < 20)
                continue;

            var chunk = text[start..(i + 1)].Trim();
            if (chunk.Length > 0) chunks.Add(chunk);
            start = i + 1;
        }

        var remainder = text[start..].Trim();
        if (remainder.Length > 0) chunks.Add(remainder);
        return chunks;
    }
}

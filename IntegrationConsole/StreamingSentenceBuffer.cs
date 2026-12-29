using System.Text;

namespace IntegrationConsole;

public sealed class StreamingSentenceBuffer
{
    private readonly StringBuilder _pending = new();

    public IReadOnlyList<string> Append(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var sentences = new List<string>();
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            _pending.Append(character);
            if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
            {
                _pending.Append('\n');
                index++;
            }

            if (character is not ('。' or '．' or '.' or '！' or '？' or '!' or '?' or '\n' or '\r') ||
                _pending.ToString().Trim().Length < 20)
                continue;

            var sentence = _pending.ToString().Trim();
            if (sentence.Length > 0)
                sentences.Add(sentence);
            _pending.Clear();
        }

        return sentences;
    }

    public string? Complete()
    {
        var remainder = _pending.ToString().Trim();
        _pending.Clear();
        return remainder.Length > 0 ? remainder : null;
    }
}

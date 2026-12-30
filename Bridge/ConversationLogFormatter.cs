using System.Text.RegularExpressions;

namespace Bridge;

public sealed record FormattedConversationLine(string Direction, string Label, string Text);

public static partial class ConversationLogFormatter
{
    [GeneratedRegex("<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();

    public static FormattedConversationLine? Format(Utterance utterance)
    {
        ArgumentNullException.ThrowIfNull(utterance);
        var label = utterance.Direction switch
        {
            "ear" => "あなた",
            "narration" => "地の文",
            "mouth" => "カレナ",
            _ => null
        };
        if (label is null)
            return null;

        var text = TagPattern().Replace(utterance.Text, "").Trim();
        return string.IsNullOrWhiteSpace(text)
            ? null
            : new FormattedConversationLine(utterance.Direction, label, text);
    }
}

using System.Text;

namespace IntegrationConsole;

public sealed record ParsedConversationResponse(string Narration, string Dialogue, bool UsedFallback);

public sealed class ConversationResponseParser
{
    public const string NarrationMarker = "【地の文】";
    public const string DialogueMarker = "【会話】";

    private readonly StringBuilder _pending = new();
    private readonly StringBuilder _narration = new();
    private readonly StringBuilder _dialogue = new();
    private readonly StringBuilder _raw = new();
    private readonly Action<string> _onNarration;
    private readonly Action<string> _onDialogue;
    private ParseState _state;
    private string _expectedMarker;
    private bool _usedFallback;
    private bool _completed;
    private bool _narrationEmitted;

    public ConversationResponseParser(Action<string>? onNarration = null, Action<string>? onDialogue = null)
    {
        _onNarration = onNarration ?? (_ => { });
        _onDialogue = onDialogue ?? (_ => { });
        _state = ParseState.Start;
        _expectedMarker = NarrationMarker;
    }

    public void Append(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (_completed)
            throw new InvalidOperationException("The response parser is already complete.");
        _raw.Append(text);

        foreach (var character in text)
        {
            if (_state == ParseState.Dialogue)
            {
                if (!_narrationEmitted)
                {
                    _narrationEmitted = true;
                    var narration = _narration.ToString();
                    if (!string.IsNullOrWhiteSpace(narration))
                        _onNarration(narration);
                }
                _dialogue.Append(character);
                _onDialogue(character.ToString());
                continue;
            }

            _pending.Append(character);
            if (_state == ParseState.Start)
            {
                if (_expectedMarker.StartsWith(_pending.ToString(), StringComparison.Ordinal))
                {
                    if (_pending.Length == _expectedMarker.Length)
                    {
                        _pending.Clear();
                        _state = ParseState.Narration;
                        _expectedMarker = DialogueMarker;
                    }
                    continue;
                }
                FallBack();
                continue;
            }

            if (_pending.ToString().EndsWith(DialogueMarker, StringComparison.Ordinal))
            {
                _pending.Length -= DialogueMarker.Length;
                _narration.Append(_pending);
                _pending.Clear();
                _state = ParseState.Dialogue;
            }
        }
    }

    public ParsedConversationResponse Complete()
    {
        if (_completed)
            return CurrentResult();
        _completed = true;

        if (_state != ParseState.Dialogue || string.IsNullOrWhiteSpace(_dialogue.ToString()))
            FallBack(wholeResponse: true);
        else if (!_narrationEmitted)
        {
            _narrationEmitted = true;
            var narration = _narration.ToString();
            if (!string.IsNullOrWhiteSpace(narration))
                _onNarration(narration);
        }
        return CurrentResult();
    }

    public static ParsedConversationResponse Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parser = new ConversationResponseParser();
        parser.Append(text);
        return parser.Complete();
    }

    private void FallBack(bool wholeResponse = false)
    {
        if (_usedFallback)
            return;
        var text = wholeResponse ? _raw.ToString() : _pending.ToString();
        _pending.Clear();
        _dialogue.Append(text);
        _state = ParseState.Dialogue;
        _usedFallback = true;
        if (text.Length > 0)
            _onDialogue(text);
    }

    private ParsedConversationResponse CurrentResult()
    {
        if (_usedFallback)
            return new ParsedConversationResponse("", _dialogue.ToString(), true);
        return new ParsedConversationResponse(_narration.ToString(), _dialogue.ToString(), false);
    }

    private enum ParseState
    {
        Start,
        Narration,
        Dialogue
    }
}

public enum KarenaExpression
{
    Happy,
    Blushing,
    WateryEyes
}

public static class KarenaExpressionClassifier
{
    private static readonly IReadOnlyDictionary<string, KarenaExpression> TagExpressions =
        new Dictionary<string, KarenaExpression>(StringComparer.Ordinal)
        {
            ["<bright>"] = KarenaExpression.Happy,
            ["<soft>"] = KarenaExpression.Happy,
            ["<shy>"] = KarenaExpression.Blushing,
            ["<flustered>"] = KarenaExpression.Blushing,
            ["<sigh>"] = KarenaExpression.WateryEyes,
            ["<whisper>"] = KarenaExpression.WateryEyes,
            ["</whisper>"] = KarenaExpression.WateryEyes,
            ["<breathy>"] = KarenaExpression.WateryEyes,
            ["<trembling>"] = KarenaExpression.WateryEyes
        };

    public static KarenaExpression Classify(string humidityLevel, int sceneStrength)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(humidityLevel);
        var humidityStrength = humidityLevel switch
        {
            "shy" => 1,
            "warm" => 2,
            "maximum" => 3,
            _ => 0
        };
        return Classify(humidityStrength, sceneStrength);
    }

    public static KarenaExpression Classify(int humidityStrength, int sceneStrength)
        => Classify(humidityStrength, sceneStrength, []);

    public static KarenaExpression Classify(int humidityStrength, int sceneStrength,
        IEnumerable<string> responseTags)
    {
        ArgumentNullException.ThrowIfNull(responseTags);
        if (humidityStrength is < 0 or > 3)
            throw new ArgumentOutOfRangeException(nameof(humidityStrength));
        if (sceneStrength is < 0 or > 3)
            throw new ArgumentOutOfRangeException(nameof(sceneStrength));

        var expression = humidityStrength >= 2 || sceneStrength >= 2
            ? KarenaExpression.WateryEyes
            : humidityStrength > 0 || sceneStrength > 0
                ? KarenaExpression.Blushing
                : KarenaExpression.Happy;
        foreach (var tag in responseTags)
            if (TagExpressions.TryGetValue(tag, out var taggedExpression) &&
                taggedExpression > expression)
                expression = taggedExpression;
        return expression;
    }
}

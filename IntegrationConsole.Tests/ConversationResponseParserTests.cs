using IntegrationConsole;

namespace IntegrationConsole.Tests;

public sealed class ConversationResponseParserTests
{
    [Fact]
    public void ParsesNarrationAndDialogueSeparately()
    {
        var parsed = ConversationResponseParser.Parse(
            "【地の文】部屋に夕日が差し込む。<soft>【会話】おかえり、あなた！");

        Assert.Equal("部屋に夕日が差し込む。<soft>", parsed.Narration);
        Assert.Equal("おかえり、あなた！", parsed.Dialogue);
        Assert.False(parsed.UsedFallback);
    }

    [Theory]
    [InlineData("こんにちは、あなた。")]
    [InlineData("【地の文】部屋が静か。会話見出しがない。")]
    [InlineData("前置き【地の文】状況【会話】言葉")]
    public void FallsBackToTheEntireResponseAsDialogue(string text)
    {
        var parsed = ConversationResponseParser.Parse(text);

        Assert.Equal("", parsed.Narration);
        Assert.Equal(text, parsed.Dialogue);
        Assert.True(parsed.UsedFallback);
    }

    [Fact]
    public void EmitsNarrationOnlyAfterDialogueSectionConfirmsTheFormat()
    {
        var narration = new List<string>();
        var dialogue = new List<string>();
        var parser = new ConversationResponseParser(narration.Add, dialogue.Add);

        parser.Append("【地の文】部屋が明るくなる。");
        Assert.Empty(narration);
        Assert.Empty(dialogue);

        parser.Append("【会話】おかえり！");
        Assert.Equal(new[] { "部屋が明るくなる。" }, narration);
        Assert.Equal("おかえり！", string.Concat(dialogue));
    }

    [Theory]
    [InlineData("normal", 0, KarenaExpression.Normal)]
    [InlineData("shy", 0, KarenaExpression.Blushing)]
    [InlineData("normal", 1, KarenaExpression.Blushing)]
    [InlineData("warm", 0, KarenaExpression.WateryEyes)]
    [InlineData("normal", 2, KarenaExpression.WateryEyes)]
    public void ClassifiesExpressionFromHumidityAndScene(string humidity, int sceneStrength,
        KarenaExpression expected) =>
        Assert.Equal(expected, KarenaExpressionClassifier.Classify(humidity, sceneStrength));

    [Theory]
    [InlineData("<bright>", KarenaExpression.Happy)]
    [InlineData("<soft>", KarenaExpression.Happy)]
    [InlineData("<shy>", KarenaExpression.Blushing)]
    [InlineData("<sigh>", KarenaExpression.WateryEyes)]
    public void ClassifiesExpressionFromResponseTags(string tag, KarenaExpression expected) =>
        Assert.Equal(expected, KarenaExpressionClassifier.Classify(0, 0, [tag]));

    [Fact]
    public void HumidityExpressionTakesPrecedenceOverGentlerResponseTags() =>
        Assert.Equal(KarenaExpression.WateryEyes,
            KarenaExpressionClassifier.Classify(2, 0, ["<soft>", "<shy>"]));

    [Theory]
    [InlineData(0, 0, KarenaExpression.Normal)]
    [InlineData(1, 0, KarenaExpression.Blushing)]
    [InlineData(0, 1, KarenaExpression.Blushing)]
    [InlineData(2, 0, KarenaExpression.WateryEyes)]
    [InlineData(0, 2, KarenaExpression.WateryEyes)]
    public void ClassifiesBaselineAndEffectiveHumidityOrSceneIndex(int humidityIndex, int sceneStrength,
        KarenaExpression expected) =>
        Assert.Equal(expected, KarenaExpressionClassifier.Classify(humidityIndex, sceneStrength));
}

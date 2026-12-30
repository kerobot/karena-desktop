using Bridge;

namespace Bridge.Tests;

public sealed class ConversationLogFormatterTests
{
    [Theory]
    [InlineData("ear", "あなた")]
    [InlineData("narration", "地の文")]
    [InlineData("mouth", "カレナ")]
    public void FormatsConversationDirectionsAndRemovesTags(string direction, string label)
    {
        var formatted = ConversationLogFormatter.Format(new Utterance
        {
            Direction = direction,
            Text = "  <soft>こんにちは、あなた。  "
        });

        Assert.NotNull(formatted);
        Assert.Equal(label, formatted.Label);
        Assert.Equal("こんにちは、あなた。", formatted.Text);
    }

    [Fact]
    public void OmitsUnknownDirectionsAndTagOnlyChunks()
    {
        Assert.Null(ConversationLogFormatter.Format(new Utterance
        {
            Direction = "debug",
            Text = "詳細"
        }));
        Assert.Null(ConversationLogFormatter.Format(new Utterance
        {
            Direction = "mouth",
            Text = "<soft>"
        }));
    }
}

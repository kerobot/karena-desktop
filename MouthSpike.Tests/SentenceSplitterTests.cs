using MouthSpike;
using Xunit;

namespace MouthSpike.Tests;

public sealed class SentenceSplitterTests
{
    [Theory]
    [InlineData("", new string[0])]
    [InlineData("  \r\n ", new string[0])]
    [InlineData("句読点のない文章", new[] { "句読点のない文章" })]
    [InlineData("短い。これも短い！次の文章を足して二十文字を超えます？最後。", new[] { "短い。これも短い！次の文章を足して二十文字を超えます？", "最後。" })]
    [InlineData("12345678901234567890\r\n短い\n最後", new[] { "12345678901234567890", "短い\n最後" })]
    [InlineData("1234567890123456789!1234567890123456789?末尾", new[] { "1234567890123456789!", "1234567890123456789?", "末尾" })]
    public void Split_CombinesShortSentencesAndKeepsFinalRemainder(string text, string[] expected)
    {
        Assert.Equal(expected, SentenceSplitter.Split(text));
    }
}

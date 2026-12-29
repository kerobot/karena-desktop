using System.Text.RegularExpressions;

namespace IntegrationConsole;

internal static class SummaryText
{
    public const string OutputInstruction = "タグ・前置き・挨拶を含めず、要約本文だけを出力してください。";

    private static readonly Regex Tags = new(@"<[^<>\r\n]+>|\[[^\[\]\r\n]+\]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Introduction = new(
        @"^(?:(?:任せて|了解|承知しました|わかりました|分かりました|はい|こんにちは|こんばんは)[！!。、,\s]*" +
        @"(?:(?:今の|これまでの|二人の|ふたりの|会話の|状況を|内容を)[^。！？!?]{0,100}(?:まとめ|要約)[^。！？!?]*)?" +
        @"|(?:以下|こちら)(?:に|は|が)[^。！？!?]{0,100}(?:まとめ|要約)[^。！？!?]*" +
        @"|(?:今回|今日|これまで)[^。！？!?]{0,100}(?:まとめ|要約)(?:するね|したよ|します|しました|です|はこちら)" +
        @"|(?:要約|まとめ)(?:します|です|はこちら)[^。！？!?]*)[。！？!！\s]*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string Clean(string text)
    {
        var result = Tags.Replace(text, "").Trim();
        while (result.Length > 0)
        {
            var newline = result.IndexOf('\n');
            var firstLine = (newline < 0 ? result : result[..newline]).Trim();
            if (!Introduction.IsMatch(firstLine))
                break;
            result = newline < 0 ? "" : result[(newline + 1)..].TrimStart();
        }
        return result;
    }
}

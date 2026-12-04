using System.Text;

namespace Icicle.Text.Tests;

public sealed class LineBreakerTests
{
    private static string Show(string text, string? lang = null)
    {
        var sb = new StringBuilder(text.Length + 16);
        var from = 0;
        foreach (var (index, required) in LineBreaker.GetBreaks(text, lang))
        {
            sb.Append(text, from, index - from);
            sb.Append(required ? '¶' : '|');
            from = index;
        }
        sb.Append(text, from, text.Length - from);
        return sb.ToString();
    }

    [Fact]
    public void BreaksAfterRunOfSpacesAndTabs()
    {
        Assert.Equal("Hello |world  |foo", Show("Hello world  foo"));
        Assert.Equal("a\t|b", Show("a\tb"));
    }

    [Fact]
    public void RequiredBreaksAfterLfCrCrlfAndLineSeparator()
    {
        Assert.Equal("a\n¶b\r\n¶c\u2028¶d", Show("a\nb\r\nc\u2028d"));
        Assert.Equal("a\n¶\n¶b", Show("a\n\nb"));
        Assert.Equal("a \n¶", Show("a \n"));
        Assert.Equal("a\r¶b", Show("a\rb"));
    }

    [Fact]
    public void BreaksAfterHyphenFollowingLetterOnly()
    {
        Assert.Equal("back-|wall |realtime\u2010|gi", Show("back-wall realtime\u2010gi"));
        Assert.Equal("-1 |x |- |y |3-4", Show("-1 x - y 3-4"));
    }

    [Fact]
    public void BreaksBetweenCjkCharactersIncludingSupplementaryHan()
    {
        Assert.Equal("中|文|排|版", Show("中文排版"));
        Assert.Equal("ひ|ら|が|な|カ|ナ|한|글", Show("ひらがなカナ한글"));
        Assert.Equal("Ａ|Ｂ|１", Show("ＡＢ１"));
        Assert.Equal("𠀀|𠀁", Show("𠀀𠀁"));
    }

    [Fact]
    public void BreaksBetweenCjkAndLatinLettersOrDigits()
    {
        Assert.Equal("打|开|Scene|面|板", Show("打开Scene面板"));
        Assert.Equal("共|3|个", Show("共3个"));
    }

    [Fact]
    public void ClosingPunctuationNeverStartsLine()
    {
        Assert.Equal("中|文，|排|版。|好", Show("中文，排版。好"));
        Assert.Equal("「测|试」|完", Show("「测试」完"));
        Assert.Equal("等|等……|完", Show("等等……完", "zh"));
        Assert.Equal("ちょっ|と|コー|ヒー", Show("ちょっとコーヒー"));
        Assert.Equal("中|文!完", Show("中文!完"));
        Assert.Equal("见|（附|录）|a", Show("见（附录）a"));
        Assert.Equal("a ) |b", Show("a ) b"));
    }

    [Fact]
    public void OpeningPunctuationNeverEndsLine()
    {
        Assert.Equal("《书|名》|和|（注）", Show("《书名》和（注）"));
        Assert.Equal("a |[b] |c", Show("a [b] c"));
    }

    [Fact]
    public void ChineseLangTreatsCurlyQuotesAndEllipsisAsCjkNextToCjk()
    {
        Assert.Equal("保|存|“main”|失|败", Show("保存“main”失败", "zh-CN"));
        Assert.Equal("保|存“main”失|败", Show("保存“main”失败", "en"));
        Assert.Equal("You’re |“right”", Show("You’re “right”", "zh-Hans"));
    }
}

using Icicle.Editor.I18n;

namespace Icicle.Core.Tests;

public sealed class I18nGeneratorTests
{
    [Fact]
    public void GeneratedCountsUseOnlyDistinctNamedPlaceholders()
    {
        Assert.Equal(0, I18nKeys.PlaceholderCount(I18nKeys.TestFormat));
        Assert.Equal(1, I18nKeys.PlaceholderCount(I18nKeys.TestBraces));
        Assert.Equal(2, I18nKeys.PlaceholderCount(I18nKeys.TestRepeated));
    }
}

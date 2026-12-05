using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.UI.Tests;

public sealed class IconsTests
{
    [Fact]
    public void CatalogHasAll135IconsInExactOrderAndFiveSizeTiers()
    {
        Assert.Equal(135, IconCatalog.Names.Length);
        Assert.Equal(135, Enum.GetValues<IconName>().Length);
        Assert.Equal<int>([12, 14, 16, 20, 32], IconCatalog.Sizes);
        Assert.Equal(0xF0000, IconCatalog.CodePointBase);
        Assert.Equal(0x1000, IconCatalog.SizeStride);
        Assert.Equal("15267632938481208f594fdd5dcabbed7f92aa7c3967522d068cc858afb7b8dd", IconCatalog.FontSha256);

        Assert.Equal("add", IconCatalog.Names[0]);
        Assert.Equal("add-keyframe", IconCatalog.Names[1]);
        Assert.Equal("material", IconCatalog.Names[58]);
        Assert.Equal("play", IconCatalog.Names[74]);
        Assert.Equal("search", IconCatalog.Names[91]);
        Assert.Equal("window-restore", IconCatalog.Names[134]);

        var values = Enum.GetValues<IconName>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < values.Length; i++)
        {
            Assert.Equal(i, (int)values[i]);
            var kebab = values[i].ToKebabName();
            Assert.Equal(IconCatalog.Names[i], kebab);
            Assert.True(seen.Add(kebab));
            Assert.True(IconCatalog.TryParse(kebab, out var parsed));
            Assert.Equal(values[i], parsed);
        }

        Assert.False(IconCatalog.TryParse("does-not-exist", out _));
    }

    [Fact]
    public void IconCodePointMapsToPlane15BySizeStrideAndNameIndex()
    {
        Assert.Equal(0xF0000, UiIcons.IconCodePoint(IconName.Add, 12));
        Assert.Equal(0xF1001, UiIcons.IconCodePoint(IconName.AddKeyframe, 14));
        Assert.Equal(0xF4086, UiIcons.IconCodePoint(IconName.WindowRestore, 32));

        var allCodePoints = new HashSet<int>();
        for (var s = 0; s < IconCatalog.Sizes.Length; s++)
        {
            var size = IconCatalog.Sizes[s];
            for (var n = 0; n < IconCatalog.Names.Length; n++)
            {
                var cp = UiIcons.IconCodePoint((IconName)n, size);
                Assert.Equal(0xF0000 + s * 0x1000 + n, cp);
                Assert.True(allCodePoints.Add(cp));
            }
        }
        Assert.Equal(135 * 5, allCodePoints.Count);

        Assert.Throws<ArgumentOutOfRangeException>(() => UiIcons.IconCodePoint(IconName.Add, 18));
        Assert.Throws<ArgumentOutOfRangeException>(() => UiIcons.IconCodePoint((IconName)999, 16));
    }

    [Fact]
    public void UiIconDefaultsToSize16()
    {
        Assert.Equal(new UiIcon(IconName.Search, 16), UiIcons.Icon(IconName.Search));
        Assert.Equal(new UiIcon(IconName.Close, 12), UiIcons.Icon(IconName.Close, 12));
        Assert.Throws<ArgumentOutOfRangeException>(() => UiIcons.Icon(IconName.Close, 24));
    }

    [Fact]
    public void IconToneColorMapsAll12TonesToSemanticTokens()
    {
        var t = DesignTokens.Resolve(Themes.BuiltinTheme(Themes.DefaultThemeId)!);
        var c = t.Color;
        IconTone[] tones =
        [
            IconTone.Default,
            IconTone.Strong,
            IconTone.Muted,
            IconTone.Disabled,
            IconTone.Accent,
            IconTone.OnAccent,
            IconTone.Success,
            IconTone.Warning,
            IconTone.Danger,
            IconTone.Info,
            IconTone.PlayRunning,
            IconTone.PlayPaused,
        ];
        UiColor[] expected =
        [
            c.Text.Secondary,
            c.Text.Primary,
            c.Text.Tertiary,
            c.Text.Disabled,
            c.Accent.Base,
            c.Text.OnAccent,
            c.Status.Success,
            c.Status.Warning,
            c.Status.Danger,
            c.Status.Info,
            c.Play.Running,
            c.Play.Paused,
        ];
        Assert.Equal(expected, tones.Select(tone => UiIcons.IconToneColor(t, tone)).ToArray());
    }
}

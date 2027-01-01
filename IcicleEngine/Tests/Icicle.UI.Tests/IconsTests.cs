using System.Security.Cryptography;
using System.Text.Json;
using Icicle.Text;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.UI.Tests;

public sealed class IconsTests
{
    [Fact]
    public void TheCatalogNamesEveryIconAndTheBundledFont()
    {
        Assert.Equal<int>([12, 14, 16, 20, 32], IconCatalog.Sizes);
        Assert.Equal(0xF0000, IconCatalog.CodePointBase);
        Assert.Equal(0x1000, IconCatalog.SizeStride);
        Assert.Equal(IconCatalog.FontSha256, Convert.ToHexStringLower(SHA256.HashData(BundledFonts.ReadBytes("icicle-icons.ttf"))));

        Assert.Equal<string>(Enum.GetNames<IconName>().Select(JsonNamingPolicy.KebabCaseLower.ConvertName), IconCatalog.Names);
        Assert.All(Enum.GetValues<IconName>(), static icon =>
        {
            Assert.True(IconCatalog.TryParse(icon.ToKebabName(), out var parsed));
            Assert.Equal(icon, parsed);
        });
        Assert.False(IconCatalog.TryParse("does-not-exist", out _));
    }

    [Fact]
    public void TheFontHasAGlyphForEveryIconAtEachSizeAndNoOther()
    {
        var font = BundledFonts.ReadBytes("icicle-icons.ttf");
        for (var s = 0; s < IconCatalog.Sizes.Length; s++)
        {
            var size = IconCatalog.Sizes[s];
            for (var n = 0; n < IconCatalog.Names.Length; n++)
            {
                var cp = UiIcons.IconCodePoint((IconName)n, size);
                Assert.Equal(0xF0000 + s * 0x1000 + n, cp);
                Assert.True(SfntInspector.SfntCovers(font, 0, (uint)cp), $"The font has no {IconCatalog.Names[n]} at {size}.");
            }
            Assert.False(SfntInspector.SfntCovers(font, 0, (uint)(0xF0000 + s * 0x1000 + IconCatalog.Names.Length)));
        }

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
    public void IconToneColorMapsEveryToneToASemanticToken()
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
        Assert.Equal(Enum.GetValues<IconTone>(), tones);
        Assert.Equal(expected, tones.Select(tone => UiIcons.IconToneColor(t, tone)).ToArray());
    }
}

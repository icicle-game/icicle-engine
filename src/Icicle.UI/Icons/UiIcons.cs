using Icicle.UI.Tokens;

namespace Icicle.UI.Icons;

/// <summary>An icon reference drawn from the text engine's <c>icon</c> font family.</summary>
public readonly record struct UiIcon(IconName Name, int Size = 16);

/// <summary>Semantic tint for an icon, selected by a control's state.</summary>
public enum IconTone
{
    Default,
    Strong,
    Muted,
    Disabled,
    Accent,
    OnAccent,
    Success,
    Warning,
    Danger,
    Info,
    PlayRunning,
    PlayPaused,
}

/// <summary>Icon code-point and tone-color lookup helpers.</summary>
public static class UiIcons
{
    /// <summary>Returns the plane-15 code point for <paramref name="name"/> at <paramref name="size"/>.</summary>
    public static int IconCodePoint(IconName name, int size)
    {
        var nameIdx = (int)name;
        if ((uint)nameIdx >= (uint)IconCatalog.Names.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown icon name.");
        }
        return IconCatalog.CodePointBase + IconCatalog.SizeIndex(size) * IconCatalog.SizeStride + nameIdx;
    }

    /// <summary>Creates a validated <see cref="UiIcon"/> (16 px by default).</summary>
    public static UiIcon Icon(IconName name, int size = 16)
    {
        _ = IconCodePoint(name, size);
        return new UiIcon(name, size);
    }

    /// <summary>Resolves the semantic color for <paramref name="tone"/> from <paramref name="tokens"/>.</summary>
    public static UiColor IconToneColor(DesignTokens tokens, IconTone tone)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var c = tokens.Color;
        return tone switch
        {
            IconTone.Default => c.Text.Secondary,
            IconTone.Strong => c.Text.Primary,
            IconTone.Muted => c.Text.Tertiary,
            IconTone.Disabled => c.Text.Disabled,
            IconTone.Accent => c.Accent.Base,
            IconTone.OnAccent => c.Text.OnAccent,
            IconTone.Success => c.Status.Success,
            IconTone.Warning => c.Status.Warning,
            IconTone.Danger => c.Status.Danger,
            IconTone.Info => c.Status.Info,
            IconTone.PlayRunning => c.Play.Running,
            IconTone.PlayPaused => c.Play.Paused,
            _ => throw new ArgumentOutOfRangeException(nameof(tone), tone, null),
        };
    }
}

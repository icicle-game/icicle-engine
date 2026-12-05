using System.Text;
using Icicle.Core;
using Icicle.Editor.I18n;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Assets;

/// <summary>Semantic hue slot inside <see cref="AssetTypeColors"/>.</summary>
public enum AssetHue
{
    Scene,
    Mesh,
    Material,
    Texture,
    Animation,
    Audio,
    Vfx,
    Script,
    Other,
}

/// <summary>Resolved display look (icon, hue, localized label, search matcher) for an Asset Kind or Importer.</summary>
public sealed record KindLook(
    IconName Icon,
    AssetHue Hue,
    Func<MessageCatalog, string> Label,
    bool Own,
    Func<string, MessageCatalog, bool> Matches);

/// <summary>Maps registered <see cref="AssetLook"/> metadata onto Editor icons, hues, and localized labels.</summary>
public static class AssetLooks
{
    /// <summary>Resolves <paramref name="id"/> (empty string means unclaimed file) to its <see cref="KindLook"/>.</summary>
    public static KindLook ForKind(string id, AssetLook? look = null)
    {
        ArgumentNullException.ThrowIfNull(id);
        var named = look?.Label ?? string.Empty;
        var iconRaw = look?.Icon ?? string.Empty;
        var hueRaw = look?.Hue ?? string.Empty;

        var isEngine = id.Length > 0 && MessageCatalog.EnUs.TryGet("assetTypes", id, out _);
        var given = named.Length > 0 ? named : TitleFromId(id);

        string ResolveLabel(MessageCatalog msg)
        {
            if (id.Length == 0) return msg.Get(I18nKeys.AssetsFile);
            return isEngine ? msg.Get("assetTypes", id) : given;
        }

        var icon = iconRaw.Length > 0 && IconCatalog.TryParse(iconRaw, out var parsed)
            ? parsed
            : IconName.File;

        var hue = hueRaw switch
        {
            "scene" => AssetHue.Scene,
            "mesh" => AssetHue.Mesh,
            "material" => AssetHue.Material,
            "texture" => AssetHue.Texture,
            "animation" => AssetHue.Animation,
            "audio" => AssetHue.Audio,
            "vfx" => AssetHue.Vfx,
            "script" => AssetHue.Script,
            _ => AssetHue.Other,
        };

        return new KindLook(
            Icon: icon,
            Hue: hue,
            Label: ResolveLabel,
            Own: id.Length > 0 && !isEngine,
            Matches: (word, msg) =>
                $"{id} {given} {ResolveLabel(msg)}".Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns the semantic accent color for <paramref name="hue"/> from <paramref name="tokens"/>.</summary>
    public static UiColor ColorOf(AssetHue hue, DesignTokens tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var c = tokens.Color.AssetType;
        return hue switch
        {
            AssetHue.Scene => c.Scene,
            AssetHue.Mesh => c.Mesh,
            AssetHue.Material => c.Material,
            AssetHue.Texture => c.Texture,
            AssetHue.Animation => c.Animation,
            AssetHue.Audio => c.Audio,
            AssetHue.Vfx => c.Vfx,
            AssetHue.Script => c.Script,
            _ => c.Other,
        };
    }

    /// <summary>Converts a <see cref="KindLook"/> into the compact <see cref="AssetKindLook"/> summary used by shared seams.</summary>
    public static AssetKindLook ToSummary(KindLook look, DesignTokens? tokens = null, MessageCatalog? messages = null)
    {
        ArgumentNullException.ThrowIfNull(look);
        var color = tokens is null ? UiColor.White : ColorOf(look.Hue, tokens);
        return new AssetKindLook(look.Icon, color, look.Label(messages ?? MessageCatalog.EnUs));
    }

    internal static string TitleFromId(string id)
    {
        if (string.IsNullOrEmpty(id)) return string.Empty;
        var dot = id.LastIndexOf('.');
        var tail = dot >= 0 ? id[(dot + 1)..] : id;
        if (tail.Length == 0) return id;
        var sb = new StringBuilder(tail.Length + 6);
        for (var i = 0; i < tail.Length; i++)
        {
            var ch = tail[i];
            if (ch is '-' or '_')
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                continue;
            }
            if (i > 0 && char.IsUpper(ch) && !char.IsUpper(tail[i - 1]) && sb.Length > 0 && sb[^1] != ' ')
                sb.Append(' ');
            sb.Append(sb.Length == 0 || sb[^1] == ' ' ? char.ToUpperInvariant(ch) : ch);
        }
        return sb.ToString();
    }
}

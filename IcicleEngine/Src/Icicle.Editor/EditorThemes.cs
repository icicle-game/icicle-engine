using System.Collections.Immutable;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Protocol;
using Icicle.Editor.Themes;
using Icicle.UI.Tokens;

namespace Icicle.Editor;

/// <summary>Projects resolved <see cref="ThemeEntry"/> values into protocol snapshots and user-facing error toasts.</summary>
public static class EditorThemes
{
    public static AvailableThemeInfo AvailableTheme(ThemeEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new AvailableThemeInfo(
            Id: entry.Id,
            Name: entry.Name,
            Mode: entry.Definition is { } def ? FormatMode(def.Seeds.Mode) : null,
            Source: FormatSource(entry.Source),
            Path: entry.Path,
            Status: FormatStatus(entry.Status),
            Diagnostics: ProjectDiagnostics(entry.Diagnostics));
    }

    public static EditorThemeInfo ThemeInfo(ThemeEntry entry, bool unsaved = false)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var diags = ProjectDiagnostics(entry.Diagnostics);
        if (entry.Definition is not { } def)
        {
            return new EditorThemeInfo(
                Id: entry.Id,
                Name: entry.Name,
                Source: FormatSource(entry.Source),
                Status: FormatStatus(entry.Status),
                Diagnostics: diags,
                Path: entry.Path,
                Unsaved: unsaved ? true : null);
        }

        var seeds = def.Seeds;
        var derived = ColorTokenDerivation.Derive(seeds, def.Overrides);
        var tokens = new Dictionary<string, string>(ColorTokenNames.All.Length, StringComparer.Ordinal);
        foreach (var token in ColorTokenNames.All)
            tokens[token.ToDotPath()] = ColorMath.ColorText(derived.Color.Get(token));

        var overrides = new Dictionary<string, string>(def.Overrides.Count, StringComparer.Ordinal);
        foreach (var (token, color) in def.Overrides)
            overrides[token.ToDotPath()] = ColorMath.ColorText(color);

        var contrast = ImmutableArray.CreateBuilder<EditorThemeContrastInfo>(derived.Contrast.Length);
        foreach (var c in derived.Contrast)
        {
            contrast.Add(new EditorThemeContrastInfo(
                Fg: c.Fg.ToDotPath(),
                Bg: c.Bg.ToDotPath(),
                Ratio: c.Ratio,
                Floor: c.Floor,
                Pass: c.Pass));
        }

        return new EditorThemeInfo(
            Id: entry.Id,
            Name: entry.Name,
            Source: FormatSource(entry.Source),
            Status: FormatStatus(entry.Status),
            Diagnostics: diags,
            Path: entry.Path,
            Unsaved: unsaved ? true : null,
            Seeds: new EditorThemeSeedsInfo(
                Mode: FormatMode(seeds.Mode),
                Hue: seeds.Base.Hue,
                Chroma: seeds.Base.Chroma,
                Accent: ColorMath.OklchText(seeds.Accent),
                Highlight: ColorMath.OklchText(seeds.Highlight),
                Contrast: seeds.Contrast),
            Overrides: overrides,
            Tokens: tokens,
            Contrast: contrast.MoveToImmutable());
    }

    /// <summary>Builds the error toast for a missing or broken theme.</summary>
    public static EditorToast ThemeToast(string id, ThemeEntry? entry, bool kept)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (entry is null)
        {
            return new EditorToast(
                ToastKind.Error,
                m => m.Format(I18nKeys.SettingsThemeNotFound, ("id", id)));
        }

        var errorCount = 0;
        foreach (var d in entry.Diagnostics)
        {
            if (d.Severity == ThemeDiagnosticSeverity.Error) errorCount++;
        }

        var detail = FirstError(entry);
        return new EditorToast(
            ToastKind.Error,
            m => m.Format(kept ? I18nKeys.SettingsThemeKept : I18nKeys.SettingsThemeBroken, ("name", entry.Name), ("errors", errorCount)),
            LocalizedDetail: detail);
    }

    /// <summary>Returns a localized formatter for the first error diagnostic of <paramref name="entry"/>, or null.</summary>
    public static Func<MessageCatalog, string>? FirstError(ThemeEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        foreach (var d in entry.Diagnostics)
        {
            if (d.Severity == ThemeDiagnosticSeverity.Error)
                return m => UserThemeCodec.FormatDiagnostic(d, m);
        }
        return null;
    }

    internal static ImmutableArray<ProtocolThemeDiagnostic> ProjectDiagnostics(ImmutableArray<ThemeDiagnostic> items)
    {
        if (items.IsDefaultOrEmpty) return [];
        var builder = ImmutableArray.CreateBuilder<ProtocolThemeDiagnostic>(items.Length);
        foreach (var d in items)
        {
            builder.Add(new ProtocolThemeDiagnostic(
                Severity: d.Severity == ThemeDiagnosticSeverity.Error ? "error" : "warning",
                Code: d.Code.ToCodeString(),
                Path: d.Path,
                Params: d.Params,
                Message: d.Message));
        }
        return builder.MoveToImmutable();
    }

    private static string FormatMode(ThemeMode mode) => mode == ThemeMode.Dark ? "dark" : "light";
    private static string FormatSource(ThemeSource source) => source == ThemeSource.Builtin ? "builtin" : "user";
    private static string FormatStatus(ThemeEntryStatus status) => status switch
    {
        ThemeEntryStatus.Ok => "ok",
        ThemeEntryStatus.Warnings => "warnings",
        ThemeEntryStatus.Broken => "broken",
        _ => "broken",
    };
}

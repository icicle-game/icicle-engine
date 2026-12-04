using Icicle.Editor.I18n;
using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.Editor;

/// <summary>
/// Per-build Editor UI context supplying resolved tokens, localized messages, formatters,
/// command tooltip lookup, and optional underlying <see cref="IUiBuildContext"/> memo boundary support.
/// </summary>
public sealed record BuildContext(
    DesignTokens Tokens,
    MessageCatalog Messages,
    Func<string, UiTooltip> CommandTooltip,
    IUiBuildContext? Ui = null,
    Action<string?>? RequestFocus = null,
    Action? Rebuild = null)
{
    public string Locale => Messages.Locale;
    public LocaleFormatters Formatters => Messages.Formatters;
}

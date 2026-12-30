using System.Globalization;

namespace Icicle.Core;

/// <summary>The language that the player reads, and the texts of the game in it.</summary>
public sealed class GameLocale
{
    public const string Pseudo = "en-XA";
    private GameCatalog _catalog;
    private GameCatalog.Translation _language;
    private bool _pseudo;
    /// <summary>Raised when another language or changed texts are in use: the moment to call <c>UiTree.Invalidate</c>.</summary>
    public event Action? Changed;
    /// <summary>The language in use, such as <c>en</c> or <c>zh-CN</c>.</summary>
    public string Language => _pseudo ? Pseudo : _language.Tag;
    /// <summary>The font family that the texts of this language ask for.</summary>
    public string Font => _language.Font;

    public GameLocale(GameCatalog catalog, string? language = null)
    {
        _catalog = catalog;
        _language = catalog.Resolve(catalog.Fallback);
        if (language is not null) Select(language);
    }

    /// <summary>
    /// Changes the language, and returns whether it is another one than before; without texts for <c>zh-CN</c> it takes
    /// <c>zh</c>, and without those the fallback language.
    /// </summary>
    public bool Select(string tag)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        var pseudo = tag.Equals(Pseudo, StringComparison.OrdinalIgnoreCase);
        var next = _catalog.Resolve(pseudo ? _catalog.Fallback : tag);
        if (_pseudo == pseudo && ReferenceEquals(next, _language)) return false;
        (_language, _pseudo) = (next, pseudo);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Takes changed texts and keeps the language: for texts that are edited while the game runs.</summary>
    public void Replace(GameCatalog catalog)
    {
        if (ReferenceEquals(catalog, _catalog)) return;
        var was = Language;
        _catalog = catalog;
        Select(was);
    }

    /// <summary>
    /// The text of <paramref name="key"/> with each <c>{name}</c> replaced by its value, from the fallback language when this one
    /// lacks it, or <c>[key]</c> when none has it; throws a <see cref="FormatException"/> for a name without a value, and for a
    /// text that needs <see cref="Count"/>.
    /// </summary>
    public string Text(string key, params ReadOnlySpan<(string Name, string Value)> arguments) =>
        Render(key, null, arguments);

    /// <summary>
    /// The text of <paramref name="key"/> for so many things, in the singular for 1 and -1, with <c>{count}</c> replaced by the
    /// number; the rest is as in <see cref="Text"/>.
    /// </summary>
    public string Count(string key, long count, params ReadOnlySpan<(string Name, string Value)> arguments) =>
        Render(key, count, arguments);

    private string Render(string key, long? count, ReadOnlySpan<(string Name, string Value)> arguments)
    {
        if (!_language.Text.TryGetValue(key, out var entry) &&
            !_catalog.Resolve(_catalog.Fallback).Text.TryGetValue(key, out entry)) return $"[{key}]";
        if (entry.One is not null && count is null)
            throw new FormatException($"'{key}' requires a count.");
        Dictionary<string, string>? values = null;
        if (count is not null || !arguments.IsEmpty)
        {
            values = new(StringComparer.Ordinal);
            if (count is { } n) values.Add("count", n.ToString(CultureInfo.InvariantCulture));
            foreach (var (name, value) in arguments) values.Add(name, value);
        }
        var pattern = count is 1 or -1 && entry.One is not null ? entry.One : entry.Other;
        return GameCatalog.Format(key, pattern, _pseudo, values);
    }

    private static SaveStore<string> Settings(PlayerStorage player) =>
        new(player.Settings, "game", 1, static value => value, static node => !string.IsNullOrWhiteSpace((string?)node)
            ? (string)node! : throw new FormatException("Invalid saved language."));

    /// <summary>Keeps the language among the preferences of the player.</summary>
    public async Task SaveAsync(PlayerStorage player, CancellationToken cancellationToken = default) =>
        await Settings(player).SaveAsync("language", Language, cancellationToken);

    /// <summary>
    /// Selects the language that <see cref="SaveAsync"/> kept, or the fallback language when it kept none; throws a
    /// <see cref="SaveSlotException"/> when it cannot be read.
    /// </summary>
    public async Task RestoreAsync(PlayerStorage player, CancellationToken cancellationToken = default)
    {
        var saved = await Settings(player).LoadAsync("language", cancellationToken);
        Select(saved?.Data ?? _catalog.Fallback);
    }
}

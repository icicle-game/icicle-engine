using System.Globalization;

namespace Icicle.Core;

/// <summary>Per-player language selection. Subscribe a UI tree's invalidation to Changed.</summary>
public sealed class GameLocale
{
    public const string Pseudo = "en-XA";
    private GameCatalog _catalog;
    private GameCatalog.Translation _language;
    private bool _pseudo;
    public event Action? Changed;
    public string Language => _pseudo ? Pseudo : _language.Tag;
    public string Font => _language.Font;

    public GameLocale(GameCatalog catalog, string? language = null)
    {
        _catalog = catalog;
        _language = catalog.Resolve(catalog.Fallback);
        if (language is not null) Select(language);
    }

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

    public void Replace(GameCatalog catalog)
    {
        if (ReferenceEquals(catalog, _catalog)) return;
        var was = Language;
        _catalog = catalog;
        Select(was);
    }

    public string Text(string key, params ReadOnlySpan<(string Name, string Value)> arguments) =>
        Render(key, null, arguments);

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

    public async Task SaveAsync(PlayerStorage player, CancellationToken cancellationToken = default) =>
        await Settings(player).SaveAsync("language", Language, cancellationToken);

    public async Task RestoreAsync(PlayerStorage player, CancellationToken cancellationToken = default)
    {
        var saved = await Settings(player).LoadAsync("language", cancellationToken);
        Select(saved?.Data ?? _catalog.Fallback);
    }
}

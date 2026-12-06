using Icicle.Editor.Selection;

namespace Icicle.Editor.Hierarchy;

/// <summary>
/// Tracks a set of Hierarchy row keys across <c>main</c> and <c>play</c>: Scene Ids persist across apps,
/// while ephemeral <c>#&lt;n&gt;</c> entity numbers stay scoped to the owning <see cref="AppSession"/> until replaced.
/// </summary>
public sealed class RowSet
{
    private readonly AppSession _main;
    private readonly Func<AppSession> _world;
    private readonly HashSet<string> _named = new(StringComparer.Ordinal);
    private readonly Dictionary<AppSession, HashSet<string>> _owned;

    public RowSet(AppSession main, AppSession game, Func<AppSession> world)
    {
        _main = main ?? throw new ArgumentNullException(nameof(main));
        ArgumentNullException.ThrowIfNull(game);
        _world = world ?? throw new ArgumentNullException(nameof(world));

        _owned = new Dictionary<AppSession, HashSet<string>>(ReferenceEqualityComparer.Instance)
        {
            [main] = new(StringComparer.Ordinal),
        };
        if (!ReferenceEquals(main, game))
            _owned[game] = new(StringComparer.Ordinal);

        foreach (var (app, own) in _owned)
            app.OnReplaced(own.Clear);
    }

    /// <summary>Bumped on every change made through this set (an App replacement clearing its keys is not counted).</summary>
    public int Version { get; private set; }

    public bool Has(string key) => _named.Contains(key) || OwnKeys().Contains(key);

    public bool Set(string key, bool on)
    {
        if (Has(key) == on) return false;
        if (on)
        {
            if (SelectionIds.TryParseEntityNumber(key, out _)) OwnKeys().Add(key);
            else _named.Add(key);
        }
        else
        {
            _named.Remove(key);
            OwnKeys().Remove(key);
        }
        Version++;
        return true;
    }

    /// <summary>Durable Scene Ids in the set.</summary>
    public IReadOnlyList<string> SceneIds => [.. _named];

    /// <summary>All keys applicable to the currently shown App.</summary>
    public IReadOnlyList<string> Keys => [.. _named, .. OwnKeys()];

    /// <summary>Remaps keys when entities are renamed between <paramref name="from"/> and <paramref name="to"/>.</summary>
    public bool Follow(EntityIndex from, EntityIndex to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);

        var moved = new List<(string Old, string Next)>();
        foreach (var key in Keys)
        {
            var next = EntityIndex.IdIn(key, from, to);
            if (!string.Equals(next, key, StringComparison.Ordinal))
                moved.Add((key, next));
        }
        if (moved.Count == 0) return false;

        var inMain = ReferenceEquals(_world(), _main);
        var own = OwnKeys();
        foreach (var (old, _) in moved)
        {
            if (inMain) Set(old, false);
            else own.Remove(old);
        }
        foreach (var (_, next) in moved)
        {
            if (inMain) Set(next, true);
            else own.Add(next);
        }
        Version++;
        return true;
    }

    public void Clear()
    {
        _named.Clear();
        foreach (var own in _owned.Values) own.Clear();
        Version++;
    }

    private HashSet<string> OwnKeys()
    {
        var current = _world();
        if (!_owned.TryGetValue(current, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            _owned[current] = set;
            current.OnReplaced(set.Clear);
        }
        return set;
    }
}

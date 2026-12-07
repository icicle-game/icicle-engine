using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Icicle.Editor.Viewport;

/// <summary>
/// The editor-wide set of shown stat groups, each switched on and off on its own like <c>stat X</c>:
/// <c>unit</c> (frame, CPU and GPU times in the corner) and the tables stacked in the middle of the view.
/// </summary>
public sealed class StatGroups
{
    public const string Unit = "unit";
    public const string Systems = "systems";
    public const string Gpu = "gpu";
    public const string Counters = "counters";
    public const string Memory = "memory";

    /// <summary>Every group, in the order the tables stack.</summary>
    public static readonly ImmutableArray<string> All = [Unit, Systems, Gpu, Counters, Memory];

    private readonly HashSet<string> _on = new(StringComparer.Ordinal) { Unit };

    /// <summary>Bumped on every change.</summary>
    public int Version { get; private set; }

    /// <summary>Raised after every change, so each view showing stats rebuilds before it next builds.</summary>
    public event Action? Changed;

    private void Bump()
    {
        Version++;
        Changed?.Invoke();
    }

    public bool Has(string group) => _on.Contains(group);

    /// <summary>Whether any table group (every group but <c>unit</c>) is shown.</summary>
    public bool AnyTable => _on.Count > (_on.Contains(Unit) ? 1 : 0);

    public void Set(string group, bool on)
    {
        if (!All.Contains(group)) throw new ArgumentException($"\"{group}\" is not a stat group; use one of {string.Join(", ", All)}.", nameof(group));
        if (on ? _on.Add(group) : _on.Remove(group)) Bump();
    }

    public void Clear()
    {
        if (_on.Count == 0) return;
        _on.Clear();
        Bump();
    }

    public JsonArray ToJson() => [.. All.Where(_on.Contains).Select(static g => (JsonNode?)JsonValue.Create(g))];

    /// <summary>Replaces the shown groups with the known names in <paramref name="groups"/>; unknown names are skipped.</summary>
    public void Load(JsonArray groups)
    {
        _on.Clear();
        foreach (var g in groups)
        {
            if (JsonNodeHelpers.TryGetString(g, out var name) && All.Contains(name)) _on.Add(name);
        }
        Bump();
    }
}

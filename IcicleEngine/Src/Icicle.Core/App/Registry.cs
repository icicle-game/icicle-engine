using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Icicle.Core;

/// <summary>Operations that Plugins may record against a <see cref="RegistryKind{T}"/>.</summary>
public enum Verb
{
    Add,
    Replace,
    Disable,
    Order,
}

public static class VerbExtensions
{
    public static string ToWireName(this Verb verb) => verb switch
    {
        Verb.Add => "add",
        Verb.Replace => "replace",
        Verb.Disable => "disable",
        Verb.Order => "order",
        _ => throw new ArgumentOutOfRangeException(nameof(verb), verb, null),
    };

    internal static string ToVerbing(this Verb verb) => verb switch
    {
        Verb.Add => "adds",
        Verb.Replace => "replaces",
        Verb.Disable => "disables",
        Verb.Order => "orders",
        _ => throw new ArgumentOutOfRangeException(nameof(verb), verb, null),
    };
}

/// <summary>Any Registry entry value carrying a stable dotted identifier.</summary>
public interface IIdentified
{
    string Id { get; }
}

/// <summary>Anything accepted by a Plugin's declarative register list or <see cref="IAppBuilder.Register"/>.</summary>
public interface IRegistrable
{
    void Apply(IAppBuilder app);
}

/// <summary>A Registry entry carrying its own <see cref="IRegistryKind"/> and self-registration hook.</summary>
public interface IDefinedEntry : IIdentified, IRegistrable
{
    IRegistryKind Kind { get; }
}

/// <summary>Ordering anchors attached to an entry; anchors from all Plugins accumulate.</summary>
public sealed record Anchors(
    IReadOnlyList<string>? Before = null,
    IReadOnlyList<string>? After = null)
{
    public bool HasAny => (Before is { Count: > 0 }) || (After is { Count: > 0 });
}

/// <summary>Type-erased view of a <see cref="RegistryKind{T}"/>.</summary>
public interface IRegistryKind
{
    string Id { get; }
    IReadOnlyList<Verb> Verbs { get; }
    IReadOnlyList<IRegistryKind> AnchorKinds { get; }
    bool Allows(Verb verb);
    string? CheckUntyped(IIdentified value);
    string? CheckReplaceUntyped(IIdentified oldValue, IIdentified nextValue);
}

/// <summary>A kind of Registry entry, compared strictly by reference identity.</summary>
public sealed class RegistryKind<T> : IRegistryKind where T : class, IIdentified
{
    private readonly Func<T, string?>? _check;
    private readonly Func<T, T, string?>? _checkReplace;
    private readonly HashSet<Verb> _verbSet;

    public RegistryKind(
        string id,
        IReadOnlyList<Verb> verbs,
        Func<T, string?>? check = null,
        Func<T, T, string?>? checkReplace = null,
        IReadOnlyList<IRegistryKind>? anchorKinds = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(verbs);
        Id = id;
        Verbs = [.. verbs];
        _verbSet = [.. verbs];
        _check = check;
        _checkReplace = checkReplace;
        AnchorKinds = anchorKinds is null ? [] : [.. anchorKinds];
    }

    public string Id { get; }
    public IReadOnlyList<Verb> Verbs { get; }
    public IReadOnlyList<IRegistryKind> AnchorKinds { get; }

    public bool Allows(Verb verb) => _verbSet.Contains(verb);

    public string? Check(T value) => _check?.Invoke(value);

    string? IRegistryKind.CheckUntyped(IIdentified value) => _check?.Invoke((T)value);

    string? IRegistryKind.CheckReplaceUntyped(IIdentified oldValue, IIdentified nextValue) =>
        _checkReplace?.Invoke((T)oldValue, (T)nextValue);

    /// <summary>Wraps <paramref name="value"/> as a self-registering entry with optional ordering anchors.</summary>
    public IRegistrable Define(T value, Anchors? anchors = null) =>
        new DelegateRegistrable(app =>
        {
            app.Add(this, value);
            if (anchors is { HasAny: true })
            {
                app.Order(this, value.Id, anchors);
            }
        });
}

internal sealed class DelegateRegistrable(Action<IAppBuilder> apply) : IRegistrable
{
    public void Apply(IAppBuilder app) => apply(app);
}

/// <summary>Declarative override helpers matching <see cref="Verb.Replace"/>, <see cref="Verb.Disable"/> and <see cref="Verb.Order"/>.</summary>
public static class RegistryOverrides
{
    public static IRegistrable Replace<T>(RegistryKind<T> kind, string id, T value)
        where T : class, IIdentified =>
        new DelegateRegistrable(app => app.Replace(kind, id, value));

    public static IRegistrable Disable<T>(RegistryKind<T> kind, string id)
        where T : class, IIdentified =>
        new DelegateRegistrable(app => app.Disable(kind, id));

    public static IRegistrable Order<T>(RegistryKind<T> kind, string id, Anchors anchors)
        where T : class, IIdentified =>
        new DelegateRegistrable(app => app.Order(kind, id, anchors));
}

/// <summary>A resolved, immutable entry in a frozen <see cref="IRegistry"/>.</summary>
public sealed record RegistryEntry<T>(
    string Id,
    string Plugin,
    T Value,
    bool Enabled,
    string? OverriddenBy,
    IReadOnlyList<string> Before,
    IReadOnlyList<string> After)
{
    /// <summary>What <see cref="OverriddenBy"/> put <see cref="Value"/> in the place of; null where nothing was replaced.</summary>
    public T? Replaced { get; init; }
}

/// <summary>Type-erased resolved entry for report generation.</summary>
public sealed record UntypedRegistryEntry(
    string KindId,
    string Id,
    string Plugin,
    IIdentified Value,
    bool Enabled,
    string? OverriddenBy,
    IReadOnlyList<string> Before,
    IReadOnlyList<string> After)
{
    internal IIdentified? Replaced { get; init; }
}

/// <summary>The frozen Registry of one App.</summary>
public interface IRegistry
{
    IReadOnlyList<RegistryEntry<T>> GetEntries<T>(RegistryKind<T> kind) where T : class, IIdentified;
    RegistryEntry<T>? GetEntry<T>(RegistryKind<T> kind, string id) where T : class, IIdentified;
    IReadOnlyList<IRegistryKind> GetKinds();
    IReadOnlyList<UntypedRegistryEntry> GetUntypedEntries(IRegistryKind kind);

    /// <summary>
    /// The Optional Plugins that are off in the App's Project and with which <paramref name="id"/>, a Component, Resource, Message
    /// or Asset Kind, would be registered: the one that does it, then those it needs. Empty when there is none.
    /// </summary>
    IReadOnlyList<string> OffPluginsOf(string id) => [];

    /// <summary>What would make this App register <paramref name="id"/>, when a Plugin has it that is off or left out; null when there is no such Plugin.</summary>
    string? HowToRegister(string id) => null;
}

/// <summary>One problem found while assembling or validating an App.</summary>
public sealed record BuildIssue(
    string Code,
    string Message,
    string? Plugin,
    string EntryId,
    string Kind = "",
    IReadOnlyList<string>? Plugins = null,
    string? Hint = null)
{
    /// <summary>The Optional Plugins with whose tables in the Project Manifest the problem would be gone; empty when that is not what is wrong.</summary>
    public IReadOnlyList<string> TurnOn { get; init; } = [];
}

/// <summary>Aggregates all <see cref="BuildIssue"/> instances discovered during App construction.</summary>
public sealed class AppBuildError : Exception
{
    public IReadOnlyList<BuildIssue> Issues { get; }

    public AppBuildError(IReadOnlyList<BuildIssue> issues)
        : base(FormatIssues(issues))
    {
        Issues = issues;
    }

    private static string FormatIssues(IReadOnlyList<BuildIssue> issues) =>
        string.Join('\n', issues.Select(static i => string.IsNullOrEmpty(i.Hint) ? i.Message : $"{i.Message} {i.Hint}"));

    /// <summary>The codes of the issues behind <paramref name="error"/>, for programs, as its message is for people; null when there are none.</summary>
    internal static JsonArray? CodesOf(Exception? error)
    {
        while (error is not (null or AppBuildError)) error = error.InnerException;
        return error is AppBuildError build
            ? new JsonArray([.. build.Issues.Select(static i => new JsonObject { ["code"] = i.Code, ["entryId"] = i.EntryId })])
            : null;
    }
}

/// <summary>Namespace, identifier, fuzzy-suggestion, and requires-graph rules for the Registry.</summary>
public static partial class RegistryRules
{
    [GeneratedRegex(@"^[a-z][a-z0-9]*(\.[A-Za-z0-9_]+)+$")]
    public static partial Regex IdRegex();

    [GeneratedRegex(@"^[a-z][a-z0-9]*(\.[A-Za-z0-9_]+)*$")]
    public static partial Regex PluginNameRegex();

    /// <summary>The 25 engine-reserved namespaces that only <c>icicle.*</c> Plugins may add entries under.</summary>
    public static IReadOnlyList<string> ReservedNamespaces { get; } =
    [
        "rpc",
        "app",
        "play",
        "world",
        "registry",
        "schedule",
        "scene",
        "log",
        "screen",
        "console",
        "perf",
        "render",
        "gi",
        "lightmap",
        "particles",
        "physics",
        "ai",
        "nav",
        "net",
        "volume",
        "audio",
        "input",
        "storage",
        "asset",
        "animation",
        "cutscene",
        "vrm",
        "editor",
        "ui",
    ];

    private static readonly HashSet<string> ReservedSet = new(ReservedNamespaces, StringComparer.Ordinal);

    public static bool IsValidId(string id) => IdRegex().IsMatch(id);

    public static bool IsValidPluginName(string name) => PluginNameRegex().IsMatch(name);

    public static bool IsReservedNamespace(string ns) => ReservedSet.Contains(ns);

    public static string NamespaceOf(string name)
    {
        var dot = name.IndexOf('.');
        return dot < 0 ? name : name[..dot];
    }

    public static bool MayAddIn(string plugin, string id)
    {
        var pluginNs = NamespaceOf(plugin);
        var idNs = NamespaceOf(id);
        return string.Equals(idNs, pluginNs, StringComparison.Ordinal) ||
               (string.Equals(pluginNs, "icicle", StringComparison.Ordinal) && ReservedSet.Contains(idNs));
    }

    /// <summary>Returns up to three candidates within a small edit distance of <paramref name="name"/>.</summary>
    public static IReadOnlyList<string> Closest(string name, IEnumerable<string> candidates)
    {
        var limit = Math.Max(2, name.Length / 3);
        return candidates
            .Select(n => (Name: n, Distance: EditDistance(name, n)))
            .Where(x => x.Distance <= limit)
            .OrderBy(x => x.Distance)
            .ThenBy(x => x.Name, StringComparer.Ordinal)
            .Take(3)
            .Select(x => x.Name)
            .ToArray();
    }

    internal static int EditDistance(string a, string b)
    {
        var row = new int[b.Length + 1];
        var next = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) row[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            next[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var sub = row[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1);
                next[j] = Math.Min(sub, Math.Min(row[j] + 1, next[j - 1] + 1));
            }
            (row, next) = (next, row);
        }
        return row[b.Length];
    }

    /// <summary>Whether <paramref name="from"/> transitively requires <paramref name="to"/>.</summary>
    public static bool Reaches(
        IReadOnlyDictionary<string, IReadOnlyList<string>> requires,
        string from,
        string to)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        stack.Push(from);
        while (stack.Count > 0)
        {
            var p = stack.Pop();
            if (!requires.TryGetValue(p, out var deps)) continue;
            foreach (var dep in deps)
            {
                if (string.Equals(dep, to, StringComparison.Ordinal)) return true;
                if (seen.Add(dep)) stack.Push(dep);
            }
        }
        return false;
    }

    /// <summary>
    /// Whether <paramref name="outer"/> requires <paramref name="inner"/> and not vice versa.
    /// Mutual cycles are peers, and no Plugin is outer to itself.
    /// </summary>
    public static bool IsOuter(
        IReadOnlyDictionary<string, IReadOnlyList<string>> requires,
        string outer,
        string inner) =>
        Reaches(requires, outer, inner) && !Reaches(requires, inner, outer);

    internal static string FormatNameList(IReadOnlyList<string> names)
    {
        if (names.Count == 0) return string.Empty;
        if (names.Count == 1) return $"\"{names[0]}\"";
        return $"{string.Join(", ", names.Take(names.Count - 1).Select(n => $"\"{n}\""))} and \"{names[^1]}\"";
    }
}

/// <summary>Records Plugin registrations and resolves them atomically into a frozen <see cref="IRegistry"/>.</summary>
public sealed class RegistryBuilder
{
    private sealed record Op(
        Verb Verb,
        string Plugin,
        IRegistryKind Kind,
        string Id,
        IIdentified? Value = null,
        IReadOnlyList<string>? Before = null,
        IReadOnlyList<string>? After = null);

    private sealed class MutableEntry(string id, string plugin, IIdentified value)
    {
        public string Id { get; } = id;
        public string Plugin { get; } = plugin;
        public IIdentified Value { get; set; } = value;
        public IIdentified? Replaced { get; set; }
        public bool Enabled { get; set; } = true;
        public string? OverriddenBy { get; set; }
        public List<string> Before { get; } = [];
        public List<string> After { get; } = [];
    }

    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _requires;
    private readonly List<Op> _ops = [];

    private readonly Func<string, IReadOnlyList<string>>? _offPluginsOf;
    private readonly Func<string, string?>? _leftOutPluginOf;

    /// <param name="offPluginsOf">Answers <see cref="IRegistry.OffPluginsOf"/>.</param>
    /// <param name="leftOutPluginOf">The Plugin that registers an id but was left out of this App alone; null when there is none.</param>
    public RegistryBuilder(IReadOnlyDictionary<string, IReadOnlyList<string>>? requires = null, Func<string, IReadOnlyList<string>>? offPluginsOf = null, Func<string, string?>? leftOutPluginOf = null)
    {
        _leftOutPluginOf = leftOutPluginOf;
        _requires = requires ?? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        _offPluginsOf = offPluginsOf;
    }

    public void Add<T>(string plugin, RegistryKind<T> kind, T value) where T : class, IIdentified =>
        _ops.Add(new Op(Verb.Add, plugin, kind, value.Id, value));

    /// <summary>Everything added so far, with the Plugin that did.</summary>
    internal IEnumerable<(string Plugin, IRegistryKind Kind, string Id)> Added => _ops.Where(static op => op.Verb == Verb.Add).Select(static op => (op.Plugin, op.Kind, op.Id));

    public void Replace<T>(string plugin, RegistryKind<T> kind, string id, T value) where T : class, IIdentified =>
        _ops.Add(new Op(Verb.Replace, plugin, kind, id, value));

    public void Disable<T>(string plugin, RegistryKind<T> kind, string id) where T : class, IIdentified =>
        _ops.Add(new Op(Verb.Disable, plugin, kind, id));

    public void Order<T>(string plugin, RegistryKind<T> kind, string id, Anchors anchors) where T : class, IIdentified =>
        _ops.Add(new Op(Verb.Order, plugin, kind, id, Before: anchors.Before, After: anchors.After));

    public IRegistry Build()
    {
        // Step 1: Kind identity check (immediate failure if two Kind instances share an id).
        var seenKinds = new Dictionary<string, Op>(StringComparer.Ordinal);
        foreach (var op in _ops)
        {
            if (!seenKinds.TryGetValue(op.Kind.Id, out var first))
            {
                seenKinds[op.Kind.Id] = op;
                continue;
            }
            if (ReferenceEquals(first.Kind, op.Kind)) continue;
            throw new AppBuildError([
                new BuildIssue(
                    "registry/two-engines",
                    $"Plugins \"{first.Plugin}\" and \"{op.Plugin}\" come from two copies of the engine, each with its own \"{op.Kind.Id}\".",
                    first.Plugin,
                    op.Id,
                    op.Kind.Id,
                    [first.Plugin, op.Plugin]),
            ]);
        }

        var issues = new List<BuildIssue>();
        void Report(Op op, string code, IReadOnlyList<string> plugins, string message, string? hint = null) =>
            issues.Add(new BuildIssue(code, message, plugins.Count > 0 ? plugins[0] : null, op.Id, op.Kind.Id, plugins, hint));

        var byKind = new Dictionary<IRegistryKind, Dictionary<string, MutableEntry>>(ReferenceEqualityComparer.Instance);
        var kindOrder = new List<IRegistryKind>();

        Dictionary<string, MutableEntry> Known(IRegistryKind kind) =>
            byKind.TryGetValue(kind, out var map) ? map : [];

        void ReportUnknown(Op op, string targetId, string what)
        {
            string? best = null;
            var bestDist = int.MaxValue;
            foreach (var candidate in Known(op.Kind).Keys)
            {
                var d = RegistryRules.EditDistance(targetId, candidate);
                if (best is null || d < bestDist)
                {
                    best = candidate;
                    bestDist = d;
                }
            }
            var hint = best is null ? null : $"Did you mean \"{best}\"?";
            issues.Add(new BuildIssue(
                "registry/unknown-id",
                $"Plugin \"{op.Plugin}\" {what}, which is not registered.",
                op.Plugin,
                targetId,
                op.Kind.Id,
                [op.Plugin],
                hint));
        }

        // Step 2: Verb permission check.
        var allowed = new List<Op>(_ops.Count);
        foreach (var op in _ops)
        {
            if (op.Kind.Allows(op.Verb))
            {
                allowed.Add(op);
            }
            else
            {
                var verbsText = string.Join(", ", op.Kind.Verbs.Select(v => v.ToWireName()));
                Report(
                    op,
                    "registry/verb-not-allowed",
                    [op.Plugin],
                    $"Plugin \"{op.Plugin}\" cannot {op.Verb.ToWireName()} {op.Kind.Id} \"{op.Id}\": {op.Kind.Id} entries allow only {verbsText}.");
            }
        }

        // Step 3: Process all Add operations.
        foreach (var op in allowed)
        {
            if (op.Verb != Verb.Add || op.Value is null) continue;
            if (!byKind.TryGetValue(op.Kind, out var entries))
            {
                entries = new Dictionary<string, MutableEntry>(StringComparer.Ordinal);
                byKind[op.Kind] = entries;
                kindOrder.Add(op.Kind);
            }
            var problem = op.Kind.CheckUntyped(op.Value);
            if (!RegistryRules.IsValidId(op.Id))
            {
                Report(
                    op,
                    "registry/invalid-id",
                    [op.Plugin],
                    $"{op.Kind.Id} \"{op.Id}\" (Plugin \"{op.Plugin}\") is not a valid id.",
                    "Ids look like \"<namespace>.<Segment>...\": a lowercase namespace, then letters, digits or \"_\".");
            }
            else if (!RegistryRules.MayAddIn(op.Plugin, op.Id))
            {
                Report(
                    op,
                    "registry/namespace",
                    [op.Plugin],
                    $"Plugin \"{op.Plugin}\" cannot add {op.Kind.Id} \"{op.Id}\": ids it adds must start with \"{RegistryRules.NamespaceOf(op.Plugin)}.\".",
                    "Add it under your own Namespace, or replace the existing entry instead.");
            }
            else if (entries.TryGetValue(op.Id, out var first))
            {
                Report(
                    op,
                    "registry/duplicate-id",
                    [first.Plugin, op.Plugin],
                    $"{op.Kind.Id} \"{op.Id}\" is added by both \"{first.Plugin}\" and \"{op.Plugin}\".",
                    "Add it once; change an entry another Plugin added with replace or disable.");
            }
            else if (problem is not null)
            {
                Report(
                    op,
                    "registry/invalid-entry",
                    [op.Plugin],
                    $"{op.Kind.Id} \"{op.Id}\" (Plugin \"{op.Plugin}\") is invalid: {problem}.");
            }
            else
            {
                entries[op.Id] = new MutableEntry(op.Id, op.Plugin, op.Value);
            }
        }

        // Step 4: Settle all Replace/Disable overrides independently of recording order.
        var overrideGroups = new Dictionary<MutableEntry, List<Op>>(ReferenceEqualityComparer.Instance);
        var overrideGroupOrder = new List<MutableEntry>();
        foreach (var op in allowed)
        {
            if (op.Verb is not (Verb.Replace or Verb.Disable)) continue;
            if (!Known(op.Kind).TryGetValue(op.Id, out var entry))
            {
                ReportUnknown(op, op.Id, $"{op.Verb.ToVerbing()} {op.Kind.Id} \"{op.Id}\"");
                continue;
            }
            if (!overrideGroups.TryGetValue(entry, out var group))
            {
                group = [];
                overrideGroups[entry] = group;
                overrideGroupOrder.Add(entry);
            }
            group.Add(op);
        }

        foreach (var entry in overrideGroupOrder)
        {
            var group = overrideGroups[entry];
            var first = group[0];

            var seenPlugins = new HashSet<string>(StringComparer.Ordinal);
            string? duplicatePlugin = null;
            foreach (var op in group)
            {
                if (!seenPlugins.Add(op.Plugin))
                {
                    duplicatePlugin = op.Plugin;
                    break;
                }
            }
            if (duplicatePlugin is not null)
            {
                Report(
                    first,
                    "registry/override-conflict",
                    [duplicatePlugin, duplicatePlugin],
                    $"{first.Kind.Id} \"{entry.Id}\" is overridden twice by \"{duplicatePlugin}\".",
                    "Override it once.");
                continue;
            }

            var outermost = group
                .Where(op => !group.Any(other => RegistryRules.IsOuter(_requires, other.Plugin, op.Plugin)))
                .ToList();
            var winner = outermost[0];
            if (outermost.Any(op => op.Verb != winner.Verb || !ReferenceEquals(op.Value, winner.Value)))
            {
                var peers = outermost.Select(op => op.Plugin).OrderBy(p => p, StringComparer.Ordinal).ToArray();
                Report(
                    first,
                    "registry/override-conflict",
                    peers,
                    $"{first.Kind.Id} \"{entry.Id}\" is overridden differently by {RegistryRules.FormatNameList(peers)}, and neither requires the other.",
                    "Override it again in a Plugin that requires both, or make one require the other.");
                continue;
            }

            if (winner.Value is not null)
            {
                var broken = winner.Kind.CheckReplaceUntyped(entry.Value, winner.Value);
                if (broken is not null)
                {
                    Report(
                        winner,
                        "registry/contract",
                        [winner.Plugin],
                        $"Plugin \"{winner.Plugin}\" cannot replace {winner.Kind.Id} \"{entry.Id}\": {broken}.");
                    continue;
                }
                (entry.Replaced, entry.Value) = (entry.Value, winner.Value);
            }
            else
            {
                entry.Enabled = false;
            }
            entry.OverriddenBy = winner.Plugin;
        }

        // Step 5: Accumulate and validate Order anchors.
        foreach (var op in allowed)
        {
            if (op.Verb != Verb.Order) continue;
            var hasEntry = Known(op.Kind).TryGetValue(op.Id, out var entry);
            var what = $"orders {op.Kind.Id} \"{op.Id}\"";
            if (!hasEntry) ReportUnknown(op, op.Id, what);

            bool AnchorExists(string anchor)
            {
                if (Known(op.Kind).ContainsKey(anchor)) return true;
                foreach (var ak in op.Kind.AnchorKinds)
                {
                    if (Known(ak).ContainsKey(anchor)) return true;
                }
                return false;
            }

            if (op.Before is not null)
            {
                foreach (var anchor in op.Before)
                {
                    if (AnchorExists(anchor)) entry?.Before.Add(anchor);
                    else ReportUnknown(op, anchor, $"{what} before \"{anchor}\"");
                }
            }
            if (op.After is not null)
            {
                foreach (var anchor in op.After)
                {
                    if (AnchorExists(anchor)) entry?.After.Add(anchor);
                    else ReportUnknown(op, anchor, $"{what} after \"{anchor}\"");
                }
            }
        }

        if (issues.Count > 0) throw new AppBuildError(issues);

        var frozen = new Dictionary<IRegistryKind, List<UntypedRegistryEntry>>(ReferenceEqualityComparer.Instance);
        var frozenById = new Dictionary<IRegistryKind, Dictionary<string, UntypedRegistryEntry>>(ReferenceEqualityComparer.Instance);
        foreach (var kind in kindOrder)
        {
            var list = new List<UntypedRegistryEntry>();
            var map = new Dictionary<string, UntypedRegistryEntry>(StringComparer.Ordinal);
            foreach (var m in byKind[kind].Values)
            {
                var u = new UntypedRegistryEntry(
                    kind.Id,
                    m.Id,
                    m.Plugin,
                    m.Value,
                    m.Enabled,
                    m.OverriddenBy,
                    [.. m.Before],
                    [.. m.After]) { Replaced = m.Replaced };
                list.Add(u);
                map[m.Id] = u;
            }
            frozen[kind] = list;
            frozenById[kind] = map;
        }

        return new FrozenRegistry(kindOrder, frozen, frozenById, _offPluginsOf, _leftOutPluginOf);
    }

    private sealed class FrozenRegistry(
        List<IRegistryKind> kinds,
        Dictionary<IRegistryKind, List<UntypedRegistryEntry>> entries,
        Dictionary<IRegistryKind, Dictionary<string, UntypedRegistryEntry>> byId,
        Func<string, IReadOnlyList<string>>? offPluginsOf,
        Func<string, string?>? leftOutPluginOf) : IRegistry
    {
        public IReadOnlyList<string> OffPluginsOf(string id) => offPluginsOf?.Invoke(id) ?? [];

        public string? HowToRegister(string id) =>
            OffPluginsOf(id) is { Count: > 0 } off ? EnginePlugins.HowToTurnOn(off)
            : leftOutPluginOf?.Invoke(id) is { } plugin ? $"The Plugin \"{plugin}\" registers it, but --without leaves that out."
            : null;

        public IReadOnlyList<IRegistryKind> GetKinds() => kinds;

        public IReadOnlyList<UntypedRegistryEntry> GetUntypedEntries(IRegistryKind kind) =>
            entries.TryGetValue(kind, out var list) ? list : [];

        public IReadOnlyList<RegistryEntry<T>> GetEntries<T>(RegistryKind<T> kind) where T : class, IIdentified
        {
            if (!entries.TryGetValue(kind, out var list)) return [];
            var result = new RegistryEntry<T>[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                result[i] = Cast<T>(list[i]);
            }
            return result;
        }

        public RegistryEntry<T>? GetEntry<T>(RegistryKind<T> kind, string id) where T : class, IIdentified =>
            byId.TryGetValue(kind, out var map) && map.TryGetValue(id, out var e) ? Cast<T>(e) : null;

        private static RegistryEntry<T> Cast<T>(UntypedRegistryEntry e) where T : class, IIdentified =>
            new(e.Id, e.Plugin, (T)e.Value, e.Enabled, e.OverriddenBy, e.Before, e.After) { Replaced = (T?)e.Replaced };
    }
}

/// <summary>Builder passed to <see cref="IPlugin.Build"/> and <see cref="IPlugin.Finish"/>.</summary>
public interface IAppBuilder
{
    IAppBuilder Add<T>(RegistryKind<T> kind, T value) where T : class, IIdentified;
    IAppBuilder Replace<T>(RegistryKind<T> kind, string id, T value) where T : class, IIdentified;
    IAppBuilder Disable<T>(RegistryKind<T> kind, string id) where T : class, IIdentified;
    IAppBuilder Order<T>(RegistryKind<T> kind, string id, Anchors anchors) where T : class, IIdentified;
    IAppBuilder AddSystems(string scheduleId, IReadOnlyList<SystemDefinition> systems, SystemPlacementOptions? placement = null);
    IAppBuilder Register(params IRegistrable?[] items);
    IAppBuilder RegisterRange(IEnumerable<IRegistrable?> items);
    IReadOnlyList<T> Added<T>(RegistryKind<T> kind) where T : class, IIdentified;
}

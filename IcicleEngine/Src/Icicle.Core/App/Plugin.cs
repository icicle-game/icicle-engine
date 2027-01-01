using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>A modular unit registering entries into an App and participating in its lifecycle.</summary>
public interface IPlugin
{
    string Name { get; }
    JsonObject? Defaults => null;

    /// <summary>The JSON Schema its config must match, or null when any will do.</summary>
    JsonObject? ConfigSchema => null;
    IReadOnlyList<PluginRef> Requires => [];

    /// <summary>What a Game offers beside the engine's Optional Plugins: each is in the App when the Project Manifest has a table for it. Read from the Game's Plugin only.</summary>
    IReadOnlyList<IPlugin> Optional => [];
    string? Provides => null;

    /// <summary>One line on what it does, for whoever chooses among the <see cref="Optional"/> Plugins of a Game.</summary>
    string? Summary => null;

    /// <summary>Its icon in the Project Settings: the name of one in the font of the engine, such as <c>audio</c>.</summary>
    string? Icon => null;
    void Build(IAppBuilder app, JsonObject config);
    void Finish(IAppBuilder app, JsonObject config) { }
    ValueTask StartAsync(PluginContext ctx, JsonObject config, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    ValueTask DisposeAsync(PluginContext ctx, JsonObject config) => ValueTask.CompletedTask;
}

/// <summary>Concrete <see cref="IPlugin"/> combining declarative <c>Register</c> items and lifecycle delegates.</summary>
public sealed class PluginDefinition : IPlugin
{
    private readonly IReadOnlyList<PluginRef>? _requires;
    private readonly Func<IReadOnlyList<PluginRef>>? _requiresFactory;
    private readonly IReadOnlyList<IRegistrable?>? _register;
    private readonly Func<JsonObject, IEnumerable<IRegistrable?>>? _registerFactory;
    private readonly Action<IAppBuilder, JsonObject>? _build;
    private readonly Action<IAppBuilder, JsonObject>? _finish;
    private readonly Func<PluginContext, JsonObject, CancellationToken, ValueTask>? _start;
    private readonly Func<PluginContext, JsonObject, ValueTask>? _dispose;

    /// <param name="config">The JSON Schema of its config, whose properties' defaults are its <paramref name="defaults"/>.</param>
    public PluginDefinition(
        string name,
        JsonObject? defaults = null,
        IReadOnlyList<PluginRef>? requires = null,
        Func<IReadOnlyList<PluginRef>>? requiresFactory = null,
        string? provides = null,
        IReadOnlyList<IRegistrable?>? register = null,
        Func<JsonObject, IEnumerable<IRegistrable?>>? registerFactory = null,
        Action<IAppBuilder, JsonObject>? build = null,
        Action<IAppBuilder, JsonObject>? finish = null,
        Func<PluginContext, JsonObject, CancellationToken, ValueTask>? start = null,
        Action<PluginContext, JsonObject>? startSync = null,
        Func<PluginContext, JsonObject, ValueTask>? dispose = null,
        Action<PluginContext, JsonObject>? disposeSync = null,
        JsonObject? config = null,
        IReadOnlyList<IPlugin>? optional = null,
        string? summary = null,
        string? icon = null)
    {
        Name = name;
        Summary = summary;
        Icon = icon;
        Optional = optional ?? [];
        ConfigSchema = config;
        Defaults = defaults ?? (config?["properties"] is JsonObject fields
            ? new JsonObject(fields.Where(static f => f.Value!["default"] is not null).Select(static f => KeyValuePair.Create(f.Key, f.Value!["default"]?.DeepClone())))
            : null);
        _requires = requires;
        _requiresFactory = requiresFactory;
        Provides = provides;
        _register = register;
        _registerFactory = registerFactory;
        _build = build;
        _finish = finish;
        _start = startSync is null ? start : (ctx, cfg, cancellationToken) =>
        {
            startSync(ctx, cfg);
            return start?.Invoke(ctx, cfg, cancellationToken) ?? ValueTask.CompletedTask;
        };
        _dispose = disposeSync is null ? dispose : (ctx, cfg) =>
        {
            disposeSync(ctx, cfg);
            return dispose?.Invoke(ctx, cfg) ?? ValueTask.CompletedTask;
        };
    }

    public string Name { get; }
    public JsonObject? Defaults { get; }
    public JsonObject? ConfigSchema { get; }
    public IReadOnlyList<PluginRef> Requires => _requiresFactory is not null ? _requiresFactory() : (_requires ?? []);
    public IReadOnlyList<IPlugin> Optional { get; }
    public string? Summary { get; }
    public string? Icon { get; }
    public string? Provides { get; }

    public void Build(IAppBuilder app, JsonObject config)
    {
        if (_register is not null) app.RegisterRange(_register);
        if (_registerFactory is not null) app.RegisterRange(_registerFactory(config));
        _build?.Invoke(app, config);
    }

    public void Finish(IAppBuilder app, JsonObject config) => _finish?.Invoke(app, config);

    public ValueTask StartAsync(PluginContext ctx, JsonObject config, CancellationToken cancellationToken = default) =>
        _start is null ? ValueTask.CompletedTask : _start(ctx, config, cancellationToken);

    public ValueTask DisposeAsync(PluginContext ctx, JsonObject config) =>
        _dispose is null ? ValueTask.CompletedTask : _dispose(ctx, config);
}

/// <summary>Runtime context delivered to <see cref="IPlugin.StartAsync"/> and <see cref="IPlugin.DisposeAsync"/>.</summary>
public sealed class PluginContext
{
    private readonly Action<Action> _onStep;

    internal PluginContext(App app, IRegistry registry, World world, IHost host, EngineLog log, Action<Action> onStep, Action<Action> onSystemsRun, Func<uint, string?> writerAt)
    {
        App = app;
        OnSystemsRun = onSystemsRun;
        WriterAt = writerAt;
        Log = log;
        Registry = registry;
        World = world;
        Host = host;
        _onStep = onStep;
    }

    internal App App { get; }
    internal EngineLog Log { get; }

    /// <summary>As <see cref="App.OnSystemsRun"/>.</summary>
    internal Action<Action> OnSystemsRun { get; }
    /// <inheritdoc cref="ScheduleRuns.WriterAt"/>
    internal Func<uint, string?> WriterAt { get; }
    public IRegistry Registry { get; }
    /// <summary>The World of the game: the place to insert Resources and to spawn the first Entities.</summary>
    public World World { get; }
    /// <summary>What the device offers: clock, input, storage and files.</summary>
    public IHost Host { get; }

    /// <summary>Calls <paramref name="listener"/> after every Step, and after every redraw of a paused game, until the game ends.</summary>
    public void OnStep(Action listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _onStep(listener);
    }
}

/// <summary>Reference to a Plugin, a configured Plugin, a <see cref="PluginGroup"/>, or a Backend contract id.</summary>
public readonly struct PluginRef
{
    internal IPlugin? Plugin { get; }
    internal JsonObject? Config { get; }
    internal PluginGroup? Group { get; }
    internal string? Contract { get; }

    private PluginRef(IPlugin? plugin, JsonObject? config, PluginGroup? group, string? contract)
    {
        Plugin = plugin;
        Config = config;
        Group = group;
        Contract = contract;
    }

    public static implicit operator PluginRef(PluginDefinition plugin) => new(plugin, null, null, null);
    /// <summary>
    /// The Plugin with <paramref name="config"/> over its defaults, or with the defaults alone for null; the game does not start
    /// with a value that the Plugin does not know, or when two Plugins ask for different ones.
    /// </summary>
    public static PluginRef From(IPlugin plugin, JsonObject? config = null) => new(plugin, config, null, null);
    public static implicit operator PluginRef((IPlugin Plugin, JsonObject Config) pair) => new(pair.Plugin, pair.Config, null, null);
    public static implicit operator PluginRef((PluginDefinition Plugin, JsonObject Config) pair) => new(pair.Plugin, pair.Config, null, null);
    public static implicit operator PluginRef(PluginGroup group) => new(null, null, group, null);
    public static implicit operator PluginRef(string contractId) => new(null, null, null, contractId);
}

/// <summary>One member inside a <see cref="PluginGroup"/>.</summary>
public sealed record PluginGroupMember(IPlugin Plugin, JsonObject? Config = null)
{
    public static implicit operator PluginGroupMember(PluginDefinition plugin) => new(plugin, null);
    public static implicit operator PluginGroupMember((IPlugin Plugin, JsonObject Config) pair) => new(pair.Plugin, pair.Config);
}

/// <summary>Immutable ordered set of Plugins; missing targets record <c>plugin/unknown-member</c> lazily.</summary>
public sealed class PluginGroup
{
    public string Name { get; }
    public IReadOnlyList<PluginGroupMember> Members { get; }
    public IReadOnlyList<string> Removed { get; }
    public IReadOnlyList<BuildIssue> Issues { get; }

    public PluginGroup(string name, IReadOnlyList<PluginGroupMember> members)
        : this(name, [.. members], [], [])
    {
    }

    private PluginGroup(
        string name,
        IReadOnlyList<PluginGroupMember> members,
        IReadOnlyList<string> removed,
        IReadOnlyList<BuildIssue> issues)
    {
        Name = name;
        Members = members;
        Removed = removed;
        Issues = issues;
    }

    public PluginGroup Without(string target) =>
        At(target, i =>
        {
            var next = Members.ToList();
            next.RemoveAt(i);
            return new PluginGroup(Name, next, [.. Removed, target], Issues);
        });

    public PluginGroup Configure(string target, JsonObject config) =>
        At(target, i =>
        {
            var next = Members.ToList();
            next[i] = next[i] with { Config = config };
            return new PluginGroup(Name, next, Removed, Issues);
        });

    public PluginGroup Replace(string target, IPlugin plugin) =>
        At(target, i =>
        {
            var next = Members.ToList();
            next[i] = next[i] with { Plugin = plugin };
            return new PluginGroup(Name, next, Removed, Issues);
        });

    public PluginGroup Add(IPlugin plugin, string? before = null, string? after = null)
    {
        var anchor = before ?? after;
        if (anchor is null)
        {
            return new PluginGroup(Name, [.. Members, new PluginGroupMember(plugin)], Removed, Issues);
        }
        return At(anchor, i =>
        {
            var next = Members.ToList();
            next.Insert(before is not null ? i : i + 1, new PluginGroupMember(plugin));
            return new PluginGroup(Name, next, Removed, Issues);
        });
    }

    private PluginGroup At(string target, Func<int, PluginGroup> transform)
    {
        for (var i = 0; i < Members.Count; i++)
        {
            if (string.Equals(Members[i].Plugin.Name, target, StringComparison.Ordinal))
                return transform(i);
        }
        var hint = $"Its members are {string.Join(", ", Members.Select(m => $"\"{m.Plugin.Name}\""))}.";
        var issue = new BuildIssue(
            "plugin/unknown-member",
            $"Plugin Group \"{Name}\" has no member \"{target}\".",
            null,
            target,
            "plugin",
            [],
            hint);
        return new PluginGroup(Name, Members, Removed, [.. Issues, issue]);
    }
}

public sealed record ResolvedPlugin(
    IPlugin Plugin,
    JsonObject Config,
    IReadOnlyList<string> Requires,
    string AddedBy);

public sealed record PluginResolution(
    IReadOnlyList<ResolvedPlugin> Plugins,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Graph,
    IReadOnlyDictionary<string, string> Backends);

public sealed record PluginResolveOptions(
    IReadOnlyList<string>? Without = null,
    IReadOnlyDictionary<string, JsonObject>? Configure = null,
    Func<string, IReadOnlyList<string>>? OffPluginsOf = null);

/// <summary>Orders Plugins DFS post-order, resolves Backend contracts, and arbitrates configs by outer requires.</summary>
public static class PluginResolver
{
    private const string AppReferrer = "";

    public static PluginResolution Resolve(
        IReadOnlyList<PluginRef> roots,
        PluginResolveOptions? options = null)
    {
        var issues = new List<BuildIssue>();
        void AddIssue(string code, string id, IReadOnlyList<string> plugins, string message, string? hint = null, IReadOnlyList<string>? turnOn = null) =>
            issues.Add(new BuildIssue(code, message, plugins.Count > 0 ? plugins[0] : null, id, "plugin", plugins, hint) { TurnOn = turnOn ?? [] });

        var byName = new Dictionary<string, IPlugin>(StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);
        var stack = new List<string>();
        var order = new List<IPlugin>();
        var refs = new Dictionary<string, List<(string Referrer, JsonObject? Config)>>(StringComparer.Ordinal);
        var direct = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var removed = new HashSet<string>(options?.Without ?? [], StringComparer.Ordinal);
        var hard = new List<(string Referrer, string Name)>();
        var contracts = new List<(string Referrer, string Contract)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void VisitPlugin(IPlugin plugin, JsonObject? config, string referrer, bool inGroup)
        {
            var name = plugin.Name;
            seen.Add(name);
            var required = !string.Equals(referrer, AppReferrer, StringComparison.Ordinal) && !inGroup;
            if (required) hard.Add((referrer, name));
            if (!required && removed.Contains(name)) return;
            if (direct.TryGetValue(referrer, out var deps)) deps.Add(name);
            if (!refs.TryGetValue(name, out var refList))
            {
                refList = [];
                refs[name] = refList;
            }
            refList.Add((referrer, config));

            if (byName.TryGetValue(name, out var known) && !ReferenceEquals(known, plugin))
            {
                AddIssue(
                    "plugin/duplicate-name",
                    name,
                    [name],
                    $"Two different Plugins are named \"{name}\".",
                    "Give each Plugin its own name.");
                return;
            }
            if (done.Contains(name)) return;
            var cycleIndex = stack.IndexOf(name);
            if (cycleIndex >= 0)
            {
                var loop = stack.Skip(cycleIndex).Append(name).ToArray();
                AddIssue(
                    "plugin/cycle",
                    name,
                    loop[..^1],
                    $"Plugins require each other in a cycle: {string.Join(" -> ", loop.Select(n => $"\"{n}\""))}.");
                return;
            }
            byName[name] = plugin;
            direct[name] = [];
            stack.Add(name);
            foreach (var r in plugin.Requires) Visit(r, name);
            stack.RemoveAt(stack.Count - 1);
            done.Add(name);
            order.Add(plugin);
        }

        void Visit(PluginRef r, string referrer)
        {
            if (r.Contract is not null)
            {
                if (direct.TryGetValue(referrer, out var deps)) deps.Add(r.Contract);
                contracts.Add((referrer, r.Contract));
            }
            else if (r.Group is not null)
            {
                issues.AddRange(r.Group.Issues);
                foreach (var rem in r.Group.Removed) removed.Add(rem);
                foreach (var m in r.Group.Members) VisitPlugin(m.Plugin, m.Config, referrer, true);
            }
            else if (r.Plugin is not null)
            {
                VisitPlugin(r.Plugin, r.Config, referrer, false);
            }
        }

        foreach (var root in roots) Visit(root, AppReferrer);

        foreach (var (referrer, name) in hard)
        {
            if (!removed.Contains(name)) continue;
            AddIssue(
                "plugin/removed-but-required",
                name,
                [referrer],
                $"\"{name}\" was removed, but \"{referrer}\" requires it.",
                $"Keep \"{name}\", or remove \"{referrer}\" too.");
        }

        var optionNames = (options?.Without ?? [])
            .Concat(options?.Configure?.Keys ?? Enumerable.Empty<string>());
        foreach (var name in optionNames)
        {
            if (!seen.Contains(name))
            {
                var off = options?.Configure?.ContainsKey(name) == true ? options.OffPluginsOf?.Invoke(name) ?? [] : [];
                AddIssue(
                    "plugin/unknown",
                    name,
                    [],
                    $"The App options name Plugin \"{name}\", which is not in the App.",
                    off.Count > 0 ? EnginePlugins.HowToTurnOn(off) : null,
                    off);
            }
        }

        var backends = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var plugin in order)
        {
            if (plugin.Provides is null) continue;
            if (!backends.TryGetValue(plugin.Provides, out var other))
            {
                backends[plugin.Provides] = plugin.Name;
            }
            else
            {
                AddIssue(
                    "plugin/duplicate-provider",
                    plugin.Provides,
                    [other, plugin.Name],
                    $"Both \"{other}\" and \"{plugin.Name}\" provide \"{plugin.Provides}\"; an App has one provider per contract.",
                    "Keep one of them.");
            }
        }

        foreach (var (referrer, contract) in contracts)
        {
            if (backends.ContainsKey(contract)) continue;
            var who = string.Equals(referrer, AppReferrer, StringComparison.Ordinal) ? "The App" : $"Plugin \"{referrer}\"";
            var plugins = string.Equals(referrer, AppReferrer, StringComparison.Ordinal) ? Array.Empty<string>() : [referrer];
            AddIssue(
                "plugin/missing-provider",
                contract,
                plugins,
                $"{who} requires \"{contract}\", but no Plugin in this App provides it.",
                $"Add a Plugin that provides \"{contract}\".");
        }

        var graph = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (name, reqs) in direct)
        {
            graph[name] = reqs.Select(r => backends.TryGetValue(r, out var provider) ? provider : r).ToArray();
        }

        bool IsOuter(string a, string b) =>
            string.Equals(a, AppReferrer, StringComparison.Ordinal)
                ? !string.Equals(b, AppReferrer, StringComparison.Ordinal)
                : !string.Equals(b, AppReferrer, StringComparison.Ordinal) && RegistryRules.IsOuter(graph, a, b);

        var resolved = new List<ResolvedPlugin>(order.Count);
        foreach (var plugin in order)
        {
            var name = plugin.Name;
            if (!RegistryRules.IsValidPluginName(name))
            {
                AddIssue(
                    "plugin/invalid-name",
                    name,
                    [name],
                    $"Plugin name \"{name}\" is not valid.",
                    "Names look like \"<namespace>.<segment>...\" with a lowercase namespace.");
            }
            else
            {
                var ns = RegistryRules.NamespaceOf(name);
                if (RegistryRules.IsReservedNamespace(ns))
                {
                    AddIssue(
                        "plugin/reserved-namespace",
                        name,
                        [name],
                        $"Plugin \"{name}\" uses the Namespace \"{ns}\", which the engine reserves.");
                }
            }

            var candidates = new List<(string Referrer, JsonObject Config)>();
            if (refs.TryGetValue(name, out var refList))
            {
                foreach (var (referrer, cfg) in refList)
                {
                    if (cfg is not null) candidates.Add((referrer, cfg));
                }
            }
            if (options?.Configure is not null && options.Configure.TryGetValue(name, out var appCfg))
            {
                candidates.Add((AppReferrer, appCfg));
            }

            var outermost = candidates
                .Where(c => !candidates.Any(o => IsOuter(o.Referrer, c.Referrer)))
                .ToList();

            if (outermost.Count > 1)
            {
                var texts = new HashSet<string>(StringComparer.Ordinal);
                foreach (var c in outermost)
                {
                    texts.Add(JsonUtil.ValidatePureJson(c.Config) is null ? JsonUtil.ToCompactJson(c.Config) : Guid.NewGuid().ToString());
                }
                if (texts.Count > 1)
                {
                    var peers = outermost
                        .Select(c => string.IsNullOrEmpty(c.Referrer) ? "the App" : c.Referrer)
                        .ToArray();
                    AddIssue(
                        "plugin/config-conflict",
                        name,
                        peers,
                        $"Plugin \"{name}\" is configured differently by {string.Join(" and ", peers.Select(p => $"\"{p}\""))}, and neither requires the other.",
                        "Configure it again in a Plugin that requires both, or in the App options.");
                }
            }

            var merged = JsonUtil.ShallowMerge(plugin.Defaults, outermost.Count > 0 ? outermost[0].Config : null);
            var jsonProblem = JsonUtil.ValidatePureJson(merged);
            if (jsonProblem is not null)
            {
                AddIssue(
                    "plugin/config-not-json",
                    name,
                    [name],
                    $"Config of Plugin \"{name}\" is not JSON data: {jsonProblem}.",
                    "Move behavior into a Registry Entry such as a System.");
            }
            else if (Protocol.JsonSchemaValidator.Validate(merged, plugin.ConfigSchema) is { } wrong)
            {
                AddIssue(
                    "plugin/config-invalid",
                    name,
                    [name],
                    $"Config of Plugin \"{name}\" is wrong: \"{wrong.Path}\" {wrong.Message}.",
                    "Give a value of the Schema, or leave it out for the default.");
            }

            var referrers = refs.TryGetValue(name, out var rl) ? rl.Select(x => x.Referrer).ToList() : [];
            var addedBy = referrers.Contains(AppReferrer, StringComparer.Ordinal)
                ? "app"
                : $"requires of {referrers[0]}";
            var uniqueReqs = direct[name].Distinct(StringComparer.Ordinal).ToArray();
            resolved.Add(new ResolvedPlugin(plugin, merged, uniqueReqs, addedBy));
        }

        if (issues.Count > 0) throw new AppBuildError(issues);
        return new PluginResolution(resolved, graph, backends);
    }
}

public sealed record ExecutorChoice(string Kind, string Reason, int? Workers = null);

public sealed record PluginReportEntry(
    string Name,
    JsonObject Config,
    JsonObject Defaults,
    IReadOnlyList<string> Requires,
    string? Provides,
    string AddedBy);

public sealed record KindReportEntry(string Id, IReadOnlyList<string> Verbs);

public sealed record RegistryReportEntry(
    string Kind,
    string Id,
    string Plugin,
    bool Enabled,
    string? OverriddenBy,
    string? Replacement,
    IReadOnlyList<string> Before,
    IReadOnlyList<string> After);

/// <summary>Snapshot of a frozen Registry and resolved Plugins with its deterministic FNV-1a 64-bit hash.</summary>
public sealed record RegistryReport(
    IReadOnlyList<PluginReportEntry> Plugins,
    IReadOnlyList<KindReportEntry> Kinds,
    IReadOnlyList<RegistryReportEntry> Entries,
    ExecutorChoice Executor,
    IReadOnlyDictionary<string, string> Backends,
    string Hash)
{
    public static RegistryReport Create(
        IRegistry registry,
        IReadOnlyList<ResolvedPlugin> plugins,
        IReadOnlyDictionary<string, string> backends,
        ExecutorChoice executor)
    {
        var pluginEntries = plugins
            .Select(p => new PluginReportEntry(
                p.Plugin.Name,
                p.Config,
                p.Plugin.Defaults ?? new JsonObject(),
                p.Requires,
                p.Plugin.Provides,
                p.AddedBy))
            .ToArray();

        var kinds = registry.GetKinds();
        var kindEntries = kinds
            .Select(k => new KindReportEntry(k.Id, k.Verbs.Select(v => v.ToWireName()).ToArray()))
            .ToArray();

        var entries = new List<RegistryReportEntry>();
        foreach (var kind in kinds)
        {
            foreach (var e in registry.GetUntypedEntries(kind))
            {
                var replacement = string.Equals(e.Value.Id, e.Id, StringComparison.Ordinal) ? null : e.Value.Id;
                entries.Add(new RegistryReportEntry(
                    kind.Id, e.Id, e.Plugin, e.Enabled, e.OverriddenBy, replacement, e.Before, e.After));
            }
        }

        var body = new JsonObject();
        var pArr = new JsonArray();
        foreach (var p in pluginEntries)
        {
            pArr.Add((JsonNode)new JsonObject
            {
                ["name"] = p.Name,
                ["config"] = p.Config.DeepClone(),
                ["defaults"] = p.Defaults.DeepClone(),
                ["requires"] = JsonUtil.StringArray(p.Requires),
                ["provides"] = p.Provides,
                ["addedBy"] = p.AddedBy,
            });
        }
        body["plugins"] = pArr;

        var kArr = new JsonArray();
        foreach (var k in kindEntries)
        {
            kArr.Add((JsonNode)new JsonObject
            {
                ["id"] = k.Id,
                ["verbs"] = JsonUtil.StringArray(k.Verbs),
            });
        }
        body["kinds"] = kArr;

        var eArr = new JsonArray();
        foreach (var e in entries)
        {
            var eo = new JsonObject
            {
                ["kind"] = e.Kind,
                ["id"] = e.Id,
                ["plugin"] = e.Plugin,
                ["enabled"] = e.Enabled,
                ["overriddenBy"] = e.OverriddenBy,
            };
            if (e.Replacement is not null) eo["replacement"] = e.Replacement;
            eo["before"] = JsonUtil.StringArray(e.Before);
            eo["after"] = JsonUtil.StringArray(e.After);
            eArr.Add((JsonNode)eo);
        }
        body["entries"] = eArr;

        var execObj = new JsonObject
        {
            ["kind"] = executor.Kind,
            ["reason"] = executor.Reason,
        };
        if (executor.Workers is int w) execObj["workers"] = w;
        body["executor"] = execObj;

        var bObj = new JsonObject();
        foreach (var (k, v) in backends) bObj[k] = v;
        body["backends"] = bObj;

        var hash = Fnv1a.Hash64(JsonUtil.ToCompactJson(body));
        return new RegistryReport(pluginEntries, kindEntries, entries, executor, backends, hash);
    }
}

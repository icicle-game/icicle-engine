using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>The Plugins of one App in order, the options its Project Manifest gives them, and what answers <see cref="IRegistry.OffPluginsOf"/> for it.</summary>
public sealed record ChosenPlugins(IReadOnlyList<PluginRef> Plugins, IReadOnlyDictionary<string, JsonObject> Options, Func<string, IReadOnlyList<string>>? OffPluginsOf = null);

/// <summary>
/// The engine Plugins a build has: <paramref name="AlwaysOn"/> for every App, and <paramref name="Optional"/> for a Project
/// whose manifest has a <c>[plugins."&lt;id&gt;"]</c> table for them. A Game offers more with <see cref="IPlugin.Optional"/>.
/// </summary>
public sealed record EnginePlugins(IReadOnlyList<PluginRef> AlwaysOn, IReadOnlyList<IPlugin> Optional)
{
    public static EnginePlugins None { get; } = new([], []);

    /// <summary>Whether this is a published Game, which carries only the Optional Plugins that were on when it was published.</summary>
    public bool Published { get; init; }

    /// <summary>The Optional Plugins a Project of <paramref name="game"/> can turn on: the engine's, then those the Game offers.</summary>
    public IReadOnlyList<IPlugin> OfferedBy(IPlugin game) => [.. Optional.Concat(game.Optional).Distinct()];

    /// <inheritdoc cref="IPlaysTogether.Together"/>
    public IReadOnlyList<StartData> Together(PlayTogether game) => (Optional.OfType<IPlaysTogether>().FirstOrDefault() ?? throw ForOnePlayer()).Together(game);

    /// <summary>What an App says that was to play with others and has no such Plugin.</summary>
    public static IcicleError ForOnePlayer() => new(IcicleErrorCodes.BadState, "The game is for one player.",
        hint: "Turn \"icicle.net\" on in Project Settings, and read what the players do from Players<T>.");

    /// <summary>
    /// The Plugins of an App of <paramref name="game"/> in order: what the <paramref name="host"/> brings, the engine's, and the Game
    /// last, so that it starts when everything it uses is there and has the last word. An Optional Plugin is among them exactly when
    /// <paramref name="project"/> has a table for it. A bare Game module, which has no Project, gets only what its code requires.
    /// Throws an <see cref="AppBuildError"/> that names every table that is wrong or missing.
    /// </summary>
    public ChosenPlugins Choose(IPlugin game, ProjectManifest? project, params IReadOnlyList<PluginRef> host)
    {
        ArgumentNullException.ThrowIfNull(game);
        var tables = project?.Plugins ?? new JsonObject();
        var offered = OfferedBy(game);
        var on = offered.Where(p => tables.ContainsKey(p.Name)).ToArray();

        PluginRef[] plugins = [.. host, .. AlwaysOn, .. on.Select(static p => PluginRef.From(p)), PluginRef.From(game)];
        if (project is not null && Problems(game, tables, offered, on, host) is { Count: > 0 } problems)
            throw new AppBuildError(problems);
        return new(plugins, tables.Where(static table => table.Value is JsonObject { Count: > 0 })
            .ToDictionary(static table => table.Key, static table => (JsonObject)table.Value!.DeepClone(), StringComparer.Ordinal),
            project is null || Published ? null : id => offered.Except(on).FirstOrDefault(plugin => plugin.Name == id || Contents(plugin, game).Contains(id)) is { } off
                ? [off.Name, .. NeedsOf(off, game).Where(need => !tables.ContainsKey(need))]
                : []);
    }

    /// <summary>The Plugins of every App of <paramref name="game"/> that a table in the Project Manifest can give options to.</summary>
    public IReadOnlyList<IPlugin> AlwaysOnWithOptions(IPlugin game) =>
        [.. WalkApp(game, OfferedBy(game), []).Reached.Values.Where(static met => met.Root.Length == 0 && met.Plugin.ConfigSchema is not null).Select(static met => met.Plugin)];

    /// <summary>The ids of the Components, Resources, Messages and Asset Kinds an Optional Plugin registers, with those of the Plugins that come with it.</summary>
    public IReadOnlySet<string> Contents(IPlugin plugin, IPlugin game)
    {
        var offered = OfferedBy(game);
        var walk = new RequiresWalk(offered);
        foreach (var always in AlwaysOn) walk.Visit(always, "", null);
        walk.Visit(PluginRef.From(plugin), plugin.Name, null);
        walk.FindProviders();
        // Not a whole App: a Plugin that the Game offers may use what only the Game registers.
        var all = App.Collect([.. AlwaysOn, PluginRef.From(plugin), .. offered.Where(p => walk.Required.ContainsKey(p.Name)).Select(static p => PluginRef.From(p))]).Registry.Added;
        IRegistryKind[] kinds = [ComponentDefinition.Kind, ResourceDefinition.Kind, MessageDefinition.Kind, AssetKindDefinition.Kind];
        return all.Where(entry => kinds.Contains(entry.Kind) && walk.Reached.TryGetValue(entry.Plugin, out var met) && met.Root == plugin.Name)
            .Select(static entry => entry.Id).ToHashSet(StringComparer.Ordinal);
    }

    private List<BuildIssue> Problems(IPlugin game, JsonObject tables, IReadOnlyList<IPlugin> offered, IPlugin[] on, IReadOnlyList<PluginRef> host)
    {
        const string File = ProjectManifestCodec.FileName;
        var issues = new List<BuildIssue>();
        void Report(string code, string id, string message, string hint, params IReadOnlyList<string> turnOn) =>
            issues.Add(new(code, message, null, id, "plugin", [], hint) { TurnOn = turnOn });

        var walk = WalkApp(game, offered, on, host);

        foreach (var (id, node) in tables)
        {
            var options = (JsonObject)node!;
            if (!walk.Reached.TryGetValue(id, out var found))
            {
                var ids = offered.Select(static p => p.Name).ToArray();
                if (Published)
                    Report("plugin/not-carried", id, $"This build does not carry the Plugin \"{id}\".", "Publish the Game again.");
                else
                    Report("plugin/unknown", id, $"{File} turns on the Plugin \"{id}\", which neither the engine nor the Game offers.",
                        (ids.FirstOrDefault(p => p.StartsWith($"{id}.", StringComparison.Ordinal)) ?? RegistryRules.Closest(id, ids).FirstOrDefault()) is { } meant
                            ? $"Did you mean \"{meant}\"?"
                            : $"They offer {RegistryRules.FormatNameList(ids)}.");
                continue;
            }

            var (plugin, root) = found;
            var optional = on.Contains(plugin);
            // A Plugin of the Game may read options it does not declare; one of the engine's declares all it reads.
            var hasOptions = plugin.ConfigSchema is not null || plugin.Defaults is not null || RegistryRules.NamespaceOf(id) != "icicle";
            if (!optional && offered.Any(p => p.Name == root))
                Report("plugin/not-optional", id, $"\"{id}\" comes with \"{root}\" and has no table of its own.", $"Remove its table from {File}.");
            else if (!optional && (options.Count == 0 || !hasOptions))
                Report("plugin/always-on", id, hasOptions ? $"\"{id}\" is always on, and its table gives it no options." : $"\"{id}\" is always on and has no options.",
                    $"Remove its table from {File}.");
            else if (options.Count > 0 && !hasOptions)
                Report("plugin/no-options", id, $"\"{id}\" has no options, but {File} gives it \"{options.First().Key}\".", "Leave its table empty.");
            else if (options.Count > 0 && walk.ConfiguredBy.TryGetValue(id, out var other))
                Report("plugin/config-twice", id, $"\"{id}\" has options in {File} and in \"{other}\".", "Keep one.");
        }

        foreach (var (id, by) in walk.Required)
        {
            if (!tables.ContainsKey(id))
                Report("plugin/not-turned-on", id, $"\"{by}\" requires \"{id}\", which {File} does not turn on.", HowToTurnOn([id]), id);
        }
        return issues;
    }

    // Everything that is in an App of the Game.
    private RequiresWalk WalkApp(IPlugin game, IReadOnlyList<IPlugin> offered, IEnumerable<IPlugin> on, params IReadOnlyList<PluginRef> host)
    {
        var walk = new RequiresWalk(offered);
        foreach (var plugin in (PluginRef[])[App.CoreAppPlugin, .. host, .. AlwaysOn]) walk.Visit(plugin, "", null);
        walk.Visit(PluginRef.From(game), game.Name, null);
        foreach (var plugin in on) walk.Visit(PluginRef.From(plugin), plugin.Name, null);
        walk.FindProviders();
        return walk;
    }

    /// <summary>The Plugins that get their options from code in an App of <paramref name="game"/> with the Plugins <paramref name="on"/>, and which Plugin gives them. The Project Manifest cannot give them any.</summary>
    public IReadOnlyDictionary<string, string> ConfiguredInCode(IPlugin game, IReadOnlyCollection<string> on)
    {
        var offered = OfferedBy(game);
        return WalkApp(game, offered, offered.Where(p => on.Contains(p.Name))).ConfiguredBy;
    }

    /// <summary>The Optional Plugins, by id, without which <paramref name="plugin"/> does not run in an App of <paramref name="game"/>, and what those need.</summary>
    public IReadOnlyCollection<string> NeedsOf(IPlugin plugin, IPlugin game)
    {
        var walk = new RequiresWalk(OfferedBy(game));
        walk.Visit(PluginRef.From(plugin), plugin.Name, null);
        walk.FindProviders();
        return [.. walk.Required.Keys.Where(id => id != plugin.Name)];
    }

    /// <summary>The Optional Plugins with whose tables in the Project Manifest <paramref name="error"/> would not have come up; empty when something else is wrong too.</summary>
    public static IReadOnlyList<string> ToTurnOn(Exception? error) => error switch
    {
        null => [],
        AppBuildError build => build.Issues.All(static issue => issue.TurnOn.Count > 0) ? [.. build.Issues.SelectMany(static issue => issue.TurnOn).Distinct()] : [],
        SceneError scene => scene.TurnOn,
        _ => ToTurnOn(error.InnerException),
    };

    internal static string HowToTurnOn(IReadOnlyList<string> ids) =>
        $"Add {string.Join(" and ", ids.Select(static id => $"[plugins.\"{id}\"]"))} to {ProjectManifestCodec.FileName}, or turn {(ids.Count > 1 ? "them" : "it")} on in Project Settings.";

    /// <summary>Follows <see cref="IPlugin.Requires"/> as <see cref="PluginResolver"/> does, and notes which Optional Plugins it meets on the way.</summary>
    private sealed class RequiresWalk(IReadOnlyList<IPlugin> offered)
    {
        private readonly List<(string Contract, string Root)> _contracts = [];

        /// <summary>Every Plugin met, with the Optional Plugin or the Game that brought it first; empty for one of every App.</summary>
        public Dictionary<string, (IPlugin Plugin, string Root)> Reached { get; } = new(StringComparer.Ordinal);

        /// <summary>The Optional Plugins that something requires, with the first Optional Plugin or Game that does.</summary>
        public Dictionary<string, string> Required { get; } = new(StringComparer.Ordinal);

        /// <summary>The Plugins that code gives options, with the first Plugin that does.</summary>
        public Dictionary<string, string> ConfiguredBy { get; } = new(StringComparer.Ordinal);

        /// <param name="by">The Plugin that requires it; null for one that is in the App of itself.</param>
        public void Visit(PluginRef reference, string root, string? by)
        {
            if (reference.Contract is { } contract) _contracts.Add((contract, root));
            foreach (var member in reference.Group?.Members ?? []) Visit(PluginRef.From(member.Plugin, member.Config), root, by);
            if (reference.Plugin is not { } plugin) return;

            var optional = offered.Contains(plugin);
            if (by is not null && optional) Required.TryAdd(plugin.Name, root);
            if (by is not null && reference.Config is { Count: > 0 }) ConfiguredBy.TryAdd(plugin.Name, by);
            if (!Reached.TryAdd(plugin.Name, (plugin, root))) return;
            foreach (var next in plugin.Requires) Visit(next, optional ? plugin.Name : root, plugin.Name);
        }

        /// <summary>Counts the Optional Plugin that provides a contract as required, where nothing met so far provides it.</summary>
        public void FindProviders()
        {
            for (var i = 0; i < _contracts.Count; i++)
            {
                var (contract, root) = _contracts[i];
                if (Reached.Values.Any(met => met.Plugin.Provides == contract)) continue;
                if (offered.FirstOrDefault(p => p.Provides == contract) is { } provider) Visit(PluginRef.From(provider), root, root);
            }
        }
    }
}

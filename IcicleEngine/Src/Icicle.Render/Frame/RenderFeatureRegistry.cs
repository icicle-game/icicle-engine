using Icicle.Core;
using Icicle.Gpu;

namespace Icicle.Render;

/// <summary>What a render feature of the game is made with.</summary>
/// <param name="Session">The GPU, on which it makes its buffers and pipelines.</param>
/// <param name="World">The World of the game.</param>
/// <param name="Host">What the device offers; null when it is not known.</param>
public sealed record RenderFeatureContext(GpuSession Session, World World, IHost? Host = null);

/// <summary>
/// Registry entry for <c>icicle.renderFeature</c>, wrapping either a ready <see cref="IRenderFeature"/> or a lazy factory.
/// A feature the factory builds belongs to the graph it is built for: if it is <see cref="IDisposable"/>, it is disposed
/// when that graph's GPU Session ends.
/// <para>
/// One that takes the place of another by <see cref="Verb.Replace"/> takes over nothing of it, also not the anchors that it was registered with.
/// It says itself what the other one says, and is refused without: <c>runsIn</c>, and its <see cref="IAnchoredFeature.Point"/> or anchors. What
/// Plugins gave the id by <see cref="Verb.Order"/> stays.
/// </para>
/// </summary>
public sealed class RenderFeatureEntry : IDefinedEntry
{
    public static readonly RegistryKind<RenderFeatureEntry> RegistryKind = new(
        "icicle.renderFeature",
        [Verb.Add, Verb.Replace, Verb.Disable, Verb.Order],
        checkReplace: static (old, next) => old.RunsIn is { } kind && next.RunsIn is null
            ? $"it does not say runsIn, and the one it replaces runs in every Render Path of RenderPathKind.{kind}"
            : null);

    private readonly IRenderFeature? _instance;
    private readonly Func<RenderFeatureContext, IRenderFeature>? _factory;

    public string Id { get; }
    public IRegistryKind Kind => RegistryKind;

    internal Anchors? Anchors { get; }

    /// <summary>The kind of Render Paths that all run it, also those of the game; null when only those do that name it.</summary>
    public RenderPathKind? RunsIn { get; }

    /// <summary>Whether each feature <see cref="Resolve"/> returns is new and its caller disposes it; a registered instance or a resource's feature belongs to its owner.</summary>
    internal bool CallerOwnsFeature { get; }

    public RenderFeatureEntry(IRenderFeature instance, Anchors? anchors = null, RenderPathKind? runsIn = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        Id = instance.Id;
        _instance = instance;
        Anchors = anchors;
        RunsIn = runsIn;
    }

    public RenderFeatureEntry(string id, Func<RenderFeatureContext, IRenderFeature> factory, Anchors? anchors = null, RenderPathKind? runsIn = null)
        : this(id, factory, anchors, runsIn, callerOwnsFeature: true)
    {
    }

    private RenderFeatureEntry(string id, Func<RenderFeatureContext, IRenderFeature> factory, Anchors? anchors, RenderPathKind? runsIn, bool callerOwnsFeature)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(factory);
        Id = id;
        _factory = factory;
        Anchors = anchors;
        RunsIn = runsIn;
        CallerOwnsFeature = callerOwnsFeature;
    }

    public IRenderFeature Resolve(RenderFeatureContext ctx) =>
        _instance ?? _factory!(ctx);

    /// <summary>What this entry and its feature say about when it runs, for a message; null when they say nothing.</summary>
    internal string? PlaceOf(IRenderFeature feature)
    {
        static string? Ids(string word, IReadOnlyList<string>? said, IReadOnlyList<string>? own) =>
            string.Join(", ", (said ?? []).Concat(own ?? []).Select(static id => $"\"{id}\"")) is { Length: > 0 } ids ? $"runs {word} {ids}" : null;
        string?[] said = [feature.Point is { } point ? $"stands at ScenePoint.{point}" : null, Ids("before", feature.Before, Anchors?.Before), Ids("after", feature.After, Anchors?.After)];
        return string.Join(" and ", said.OfType<string>()) is { Length: > 0 } all ? all : null;
    }

    public void Apply(IAppBuilder app)
    {
        app.Add(RegistryKind, this);
        if (Anchors is { HasAny: true }) app.Order(RegistryKind, Id, Anchors);
    }

    /// <param name="runsIn">The kind of Render Paths that all run it, also those of the game; without one only those do that name it.</param>
    public static RenderFeatureEntry Define(IRenderFeature feature, Anchors? anchors = null, RenderPathKind? runsIn = null) =>
        new(feature, anchors, runsIn);

    /// <param name="runsIn">The kind of Render Paths that all run it, also those of the game; without one only those do that name it.</param>
    public static RenderFeatureEntry Define(string id, Func<RenderFeatureContext, IRenderFeature> factory, Anchors? anchors = null, RenderPathKind? runsIn = null) =>
        new(id, factory, anchors, runsIn);

    /// <summary>Creates lazy <see cref="RenderFeatureEntry"/> definitions looking up each id from an object resource's feature list.</summary>
    public static RenderFeatureEntry[] FromResource<T>(
        ResourceDefinition resource,
        Func<T, IReadOnlyList<IRenderFeature>> getFeatures,
        params string[] ids) where T : class =>
        FromResource(resource, getFeatures, runsIn: null, ids);

    /// <summary>The same for Render Features that every Render Path of a kind runs.</summary>
    public static RenderFeatureEntry[] FromResource<T>(
        ResourceDefinition resource,
        Func<T, IReadOnlyList<IRenderFeature>> getFeatures,
        RenderPathKind? runsIn,
        params string[] ids) where T : class
    {
        var result = new RenderFeatureEntry[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            var id = ids[i];
            result[i] = new RenderFeatureEntry(id, ctx =>
            {
                var holder = ctx.World.GetObjectResource<T>(resource)
                    ?? throw new InvalidOperationException($"Resource \"{resource.Id}\" is missing while creating Render Feature \"{id}\".");
                foreach (var f in getFeatures(holder))
                {
                    if (f.Id == id) return f;
                }
                throw new InvalidOperationException($"Resource \"{resource.Id}\" does not provide Render Feature \"{id}\".");
            }, anchors: null, runsIn, callerOwnsFeature: false);
        }
        return result;
    }
}

/// <summary>Registry entry for <c>icicle.renderPath</c> (<see cref="Verb.Add"/> and <see cref="Verb.Replace"/>).</summary>
public sealed class RenderPathEntry(RenderPath path) : IDefinedEntry, ICameraPath
{
    public static readonly RegistryKind<RenderPathEntry> RegistryKind = new(
        "icicle.renderPath",
        [Verb.Add, Verb.Replace]);

    public RenderPath Path { get; } = path;
    public string Id => Path.Id;
    public IRegistryKind Kind => RegistryKind;
    int ICameraPath.Rank => (int)Path.Kind;

    public void Apply(IAppBuilder app) => app.Add(RegistryKind, this);

    /// <summary>The registered Render Paths, which run what they name and what runs in every path of their kind.</summary>
    internal static IEnumerable<RenderPath> All(IRegistry registry)
    {
        var features = registry.GetEntries(RenderFeatureEntry.RegistryKind);
        foreach (var entry in registry.GetEntries(RegistryKind))
        {
            if (!entry.Enabled) continue;
            var path = entry.Value.Path;
            yield return path with { Features = [.. path.Features.Union(features.Where(feature => feature.Value.RunsIn == path.Kind).Select(static feature => feature.Id), StringComparer.Ordinal)] };
        }
    }
}

/// <summary>Lightweight no-op view feature placeholder so optional downstream path features remain replaceable.</summary>
internal sealed class NoOpViewFeature(string id) : IViewFeature
{
    public string Id { get; } = id;
    public IReadOnlyList<string>? Before => null;
    public IReadOnlyList<string>? After => null;
    public void Setup(IGraphBuilder graph, ViewContext view) { }
}

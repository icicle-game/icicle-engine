using Icicle.Gpu;

namespace Icicle.Render.Features;

/// <summary>A View Feature whose <see cref="Setup"/> is a delegate, for a module that owns several.</summary>
public sealed class DelegateViewFeature(
    string id,
    Action<IGraphBuilder, ViewContext> setup,
    IReadOnlyList<string>? before = null,
    IReadOnlyList<string>? after = null,
    IReadOnlyList<string>? publishes = null,
    ScenePoint? point = null) : IViewFeature
{
    public string Id { get; } = id;
    public IReadOnlyList<string>? Before { get; } = before;
    public IReadOnlyList<string>? After { get; } = after;
    public IReadOnlyList<string>? Publishes { get; } = publishes;
    public ScenePoint? Point { get; } = point;
    public void Setup(IGraphBuilder graph, ViewContext view) => setup(graph, view);
}

/// <summary>A Frame Feature whose <see cref="Setup"/> is a delegate.</summary>
public sealed class DelegateFrameFeature(
    string id,
    Action<IGraphBuilder> setup,
    IReadOnlyList<string>? before = null,
    IReadOnlyList<string>? after = null,
    IReadOnlyList<string>? publishes = null) : IFrameFeature
{
    public string Id { get; } = id;
    public IReadOnlyList<string>? Before { get; } = before;
    public IReadOnlyList<string>? After { get; } = after;
    public IReadOnlyList<string>? Publishes { get; } = publishes;
    public void Setup(IGraphBuilder graph) => setup(graph);
}

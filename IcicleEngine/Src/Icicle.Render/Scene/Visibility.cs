using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Render;

/// <summary>Non-world render-side hiding/isolation state updated by <c>render.set_hidden</c>.</summary>
public sealed record RenderHiddenState(
    IReadOnlySet<Entity> Entities,
    bool Only,
    int Version);

/// <summary>Whether an Entity shows.</summary>
public enum VisibilityMode
{
    /// <summary>Shows unless a parent is hidden.</summary>
    Inherited,
    /// <summary>Does not show, nor does anything below it in the Hierarchy.</summary>
    Hidden,
}

public enum VisibilityState
{
    Visible,
    Hidden,
}

/// <summary>Hides an Entity and everything below it in the Hierarchy. Simulation, physics and animation go on.</summary>
[IcicleComponent("icicle.Visibility", Icon = "visible", Track = true)]
public partial struct Visibility
{
    /// <summary>Whether this Entity hides itself.</summary>
    public VisibilityMode Mode;
}

/// <summary>Whether an Entity shows once all its parents are counted in. The engine writes it; a Game only reads it.</summary>
[IcicleComponent("icicle.InheritedVisibility", Derived = true)]
public partial struct InheritedVisibility
{
    /// <summary>Hidden when the Entity or any of its parents is.</summary>
    public VisibilityState State;
}

/// <summary><c>icicle.Visibility</c>, <c>icicle.InheritedVisibility</c>, hierarchy propagation, and <c>render.set_hidden</c>.</summary>
public static class VisibilityComponents
{
    public static ComponentDefinition<Visibility> Visibility => global::Icicle.Render.Visibility.Definition;

    public static ComponentDefinition<InheritedVisibility> InheritedVisibility => global::Icicle.Render.InheritedVisibility.Definition;

    /// <summary>What the Editor keeps from being drawn while someone works on the Scene; it is not part of the game.</summary>
    public static ResourceDefinition<RenderHiddenState> RenderHidden { get; } =
        ResourceDefinition.DefineObject<RenderHiddenState>("icicle.RenderHidden", state: false);

    private static readonly ColumnField<uint> InheritedState = InheritedVisibility.Schema.Column<uint>("state");

    /// <summary>Whether the Entity is drawn: neither it nor an Entity above it is hidden, and the Editor does not hide it either.</summary>
    public static bool Drawn(VisibilityState inherited, RenderHiddenState? hidden, Entity entity) =>
        inherited == VisibilityState.Visible && !IsHidden(hidden, entity);

    /// <summary>The same for a row of the <see cref="InheritedVisibility"/> column.</summary>
    public static bool Drawn(in ColumnView inherited, int row, RenderHiddenState? hidden, Entity entity) =>
        inherited.Get(InheritedState, row) == 0u && !IsHidden(hidden, entity);

    private static bool IsHidden(RenderHiddenState? hidden, Entity entity) =>
        hidden is not null && (hidden.Entities.Count == 0 ? hidden.Only : hidden.Entities.Contains(entity) != hidden.Only);
}

public static class VisibilityPlugin
{
    public static SystemDefinition PropagateSystem { get; } = SystemDefinition.Define(
        "icicle.visibility.propagate",
        on: CoreSchedules.PostUpdate,
        after: [TransformPlugin.TransformSetId],
        paramsMap: new()
        {
            ["states"] = SystemParam.Query([QueryTerm.Read(VisibilityComponents.InheritedVisibility)]),
            ["inherited"] = SystemParam.Query([QueryTerm.Write(VisibilityComponents.InheritedVisibility)]),
            ["modes"] = SystemParam.Query([QueryTerm.Read(VisibilityComponents.Visibility)]),
            ["parents"] = SystemParam.Query([QueryTerm.Read(CoreComponents.ChildOf)]),
            ["toggled"] = SystemParam.Query([], new QueryFilter(Changed: [VisibilityComponents.Visibility])),
            ["reparented"] = SystemParam.Query([], new QueryFilter(Changed: [CoreComponents.ChildOf])),
            ["moved"] = SystemParam.Query([], new QueryFilter(Changed: [VisibilityComponents.InheritedVisibility])),
            ["unset"] = SystemParam.ReadMessages(LifecycleMessage.Removed(VisibilityComponents.Visibility)),
            ["orphaned"] = SystemParam.ReadMessages(LifecycleMessage.Removed(CoreComponents.ChildOf)),
        },
        run: static ctx =>
        {
            var removals = ctx.MessagesReader("unset").DrainCount() + ctx.MessagesReader("orphaned").DrainCount();
            if (removals == 0 &&
                !ctx.Query("toggled").Any() &&
                !ctx.Query("reparented").Any() &&
                !ctx.Query("moved").Any())
            {
                return;
            }

            var states = ctx.Query("states");
            var inherited = ctx.Query("inherited");
            var modes = ctx.Query("modes");
            var parents = ctx.Query("parents");

            var cache = new Dictionary<Entity, bool>();
            var chain = new List<Entity>();
            bool IsHidden(Entity e)
            {
                chain.Clear();
                Entity? cur = e;
                var h = false;
                while (cur is { } c)
                {
                    if (cache.TryGetValue(c, out var known))
                    {
                        h = known;
                        break;
                    }
                    chain.Add(c);
                    var pRow = parents.Get(c);
                    cur = pRow is not null ? pRow.GetField<Entity>(CoreComponents.ChildOf, "parent") : null;
                }
                for (var i = chain.Count - 1; i >= 0; i--)
                {
                    var link = chain[i];
                    if (!h)
                    {
                        var mRow = modes.Get(link);
                        if (mRow is not null && mRow.GetField<string>(VisibilityComponents.Visibility, "mode") == "hidden")
                            h = true;
                    }
                    cache[link] = h;
                }
                return h;
            }

            states.ForEach((e, row) =>
            {
                var next = IsHidden(e) ? "hidden" : "visible";
                var current = row.GetField<string>(VisibilityComponents.InheritedVisibility, "state");
                if (current == next) return;
                var wRow = inherited.Get(e);
                wRow?.SetField(VisibilityComponents.InheritedVisibility, "state", next);
            });
        });

    public static InspectionMethodDefinition SetHiddenMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_hidden",
        "Sets Render Hiding: hides the given Entities (or with only=true isolates them) without modifying the World.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["entities"] = new JsonObject { ["type"] = "array", ["items"] = ValueCodec.EntityRefSchema },
                ["only"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
            },
            ["required"] = RenderJson.Strings(["entities"]),
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (parameters, ctx) =>
        {
            var set = parameters.Entities(ctx.App.World, "entities").ToHashSet();
            var only = parameters.Bool("only");
            var prev = ctx.App.World.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
            ctx.App.World.InsertObjectResource(
                VisibilityComponents.RenderHidden,
                new RenderHiddenState(set, only, (prev?.Version ?? 0) + 1));
            return new JsonObject();
        });

    public static PluginDefinition Plugin { get; } = new(
        "icicle.visibility",
        requires: [TransformPlugin.Instance],
        register:
        [
            VisibilityComponents.Visibility,
            VisibilityComponents.InheritedVisibility,
            VisibilityComponents.RenderHidden,
            SetHiddenMethod,
            PropagateSystem,
        ],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(
                VisibilityComponents.RenderHidden,
                new RenderHiddenState(new HashSet<Entity>(), false, 0));
        });
}

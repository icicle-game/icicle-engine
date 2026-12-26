using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Render.Extract;

/// <summary>Non-world render-side hiding/isolation state updated by <c>render.set_hidden</c>.</summary>
public sealed record RenderHiddenState(
    IReadOnlySet<Entity> Entities,
    bool Only,
    int Version);

/// <summary><c>icicle.Visibility</c>, <c>icicle.InheritedVisibility</c>, hierarchy propagation, and <c>render.set_hidden</c>.</summary>
public static class VisibilityComponents
{
    public static ComponentDefinition Visibility { get; } = ComponentDefinition.Define(
        "icicle.Visibility",
        ComponentSchema.Create(("mode", FieldSchema.EnumOf("inherited", "hidden"))),
        track: true);

    public static ComponentDefinition InheritedVisibility { get; } = ComponentDefinition.Define(
        "icicle.InheritedVisibility",
        ComponentSchema.Create(("state", FieldSchema.EnumOf("visible", "hidden"))),
        derived: true);

    public static ResourceDefinition RenderHidden { get; } =
        ResourceDefinition.DefineObject<RenderHiddenState>("icicle.RenderHidden", state: false);

    private static readonly ColumnField<uint> InheritedState = InheritedVisibility.Schema.Column<uint>("state");

    public static bool Drawn(string inheritedState, RenderHiddenState? hidden, Entity entity) =>
        inheritedState == "visible" && !IsHidden(hidden, entity);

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
                ["only"] = new JsonObject { ["type"] = "boolean" },
            },
            ["required"] = RenderJson.Strings(["entities"]),
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (parameters, ctx) =>
        {
            var arr = parameters["entities"] as JsonArray
                ?? throw IcicleError.InvalidParams("entities", "must be an array");
            var set = new HashSet<Entity>(arr.Count);
            for (var i = 0; i < arr.Count; i++)
                set.Add(ValueCodec.ResolveEntity(ctx.App.World, arr[i], $"entities[{i}]"));
            var only = RenderJson.OptBool(parameters, "only") ?? false;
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

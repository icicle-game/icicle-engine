using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Physics.Nav;
using Icicle.Render.Extract;

[IcicleComponent("watch.Relic")]
public partial struct RelicComponent
{
    public bool Taken;
}

/// <summary>What a guard sees: nothing behind a wall, too far off, or outside the angle to either side.</summary>
[IcicleComponent("watch.Sight")]
public partial struct SightComponent
{
    public Entity Thief;
    [IcicleField(Default = 8f)] public float Range;
    [IcicleField(Default = 0.6f)] public float Angle;
    public bool Sees;

    /// <summary>Where the thief was last seen or heard.</summary>
    public Vector3 Place;
}

// The states of the tree give the rest.

/// <summary>Where the guard goes: to the next place of his round, or to where the thief was last seen or heard.</summary>
[IcicleComponent("watch.Goal")]
public partial struct GoalComponent
{
    public bool LastSeen;
    public bool Set;
}

/// <summary>Turns on the spot, in radians per second.</summary>
[IcicleComponent("watch.Turn")]
public partial struct TurnComponent
{
    public float Speed;
}

/// <summary>The thief is caught, and starts again.</summary>
[IcicleComponent("watch.Caught")]
public partial struct CaughtComponent
{
    public bool Done;
}

/// <summary>How fast somebody really moves, whoever moves him.</summary>
[IcicleComponent("watch.Stride")]
public partial struct StrideComponent
{
    public Vector3 Last;
    public float Speed;
}

/// <summary>
/// Steal the relic and bring it back to the gate while a guard walks his round. What the guard is up to is decided by
/// <c>Assets/Guard.statetree</c>: its states give him Components, and the Systems here do what each of these says.
/// How it looks is up to <c>Assets/Animations/Guard.animgraph</c>, which only hears how fast he goes and whether he looks around.
/// </summary>
public static class Game
{
    private const float ThiefSpeed = 3.2f;
    private const float Reach = 1.1f;
    private const float EyeHeight = 1f;
    // The places of the parameters in both Animation Graphs: "speed", then "looking" of the guard and "carry" of the thief.
    private const int Speed = 0;
    private const int Doing = 1;
    private static readonly Vector3 Gate = new(-10, 0, 6);
    private static readonly Vector3 Pedestal = new(10, 0, -6);

    public static ComponentDefinition Thief { get; } = ComponentDefinition.DefineTag("watch.Thief");

    /// <summary>The places of a round, and which comes next.</summary>
    public static ComponentDefinition Route { get; } = ComponentDefinition.Define(
        "watch.Route", ComponentSchema.Create(("points", FieldSchema.Array(FieldSchema.Vec3f, 4)), ("next", FieldSchema.U32)));

    /// <summary>The color of the lamp that the guard carries, which a state gives.</summary>
    public static ComponentDefinition Lantern { get; } = ComponentDefinition.Define("watch.Lantern", ComponentSchema.Create(("color", FieldSchema.Vec3f.Color())));

    public static ComponentDefinition Lamp { get; } = ComponentDefinition.DefineTag("watch.Lamp");

    private static ComponentDefinition<TransformData> Transform => CoreComponents.Transform;
    private static ComponentDefinition<SightComponent> Sight => SightComponent.Definition;
    private static ComponentDefinition<GoalComponent> Goal => GoalComponent.Definition;
    private static ComponentDefinition<StrideComponent> Stride => StrideComponent.Definition;

    private static readonly SystemDefinition BakeSystem = SystemDefinition.Define(
        "watch.bake",
        on: CoreSchedules.First,
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["store"] = SystemParam.Res(NavResources.NavMeshResource),
            ["walls"] = SystemParam.Query([], new QueryFilter(With: [PhysicsComponents.Collider])),
        },
        run: static ctx =>
        {
            if (ctx.Resource<NavMeshStore>("store").Mesh is null && ctx.Query("walls").Any()) NavPlugin.BakeFromWorld(ctx.World);
        });

    private static readonly SystemDefinition WalkSystem = SystemDefinition.Define(
        "watch.walk",
        on: CoreSchedules.Update,
        before: [StateTreePlugin.StepSystemId],
        paramsMap: new()
        {
            ["input"] = SystemParam.Res(InputPlugin.InputState),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["store"] = SystemParam.Res(NavResources.NavMeshResource),
            ["thieves"] = SystemParam.Query([QueryTerm.Write(Transform)], new QueryFilter(With: [Thief])),
        },
        run: static ctx =>
        {
            var (x, z) = ctx.Resource<InputStateStore>("input").Axis2d("walk");
            if ((x, z) == (0.0, 0.0) || ctx.Resource<NavMeshStore>("store").Mesh is not { } mesh) return;
            var dt = ctx.Resource<TimeData>("time").Dt;
            var step = new Vector3((float)x, 0, (float)z) * ThiefSpeed * dt;
            ctx.Query("thieves").ForEach((_, row) =>
            {
                // The walkable ground ends before the walls, so the nearest point on it slides along them.
                var at = row.Get(Transform);
                var to = at.Translation + step;
                if (mesh.NearestPoint(to.X, to.Y, to.Z) is { } on) row.Set(Transform, Turned(at, OffAhead(at, step), 14 * dt) with { Translation = new Vector3(on.X, 0, on.Z) });
            });
        });

    private static readonly SystemDefinition SeeSystem = SystemDefinition.Define(
        "watch.see",
        on: CoreSchedules.Update,
        after: ["watch.walk"],
        before: [StateTreePlugin.StepSystemId],
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["queries"] = SystemParam.Res(PhysicsResources.Queries),
            ["guards"] = SystemParam.Query([QueryTerm.Write(Sight), QueryTerm.Read(Transform)]),
        },
        run: static ctx =>
        {
            var (world, queries) = (ctx.World, ctx.Resource<IPhysicsQueries>("queries"));
            ctx.Query("guards").ForEach((_, row) =>
            {
                var (sight, at) = (row.Get(Sight), row.Get(Transform));
                if (!world.TryGet(sight.Thief, Transform, out var thief)) return;
                var to = thief.Translation - at.Translation;
                var far = to.Length();
                sight.Sees = far > 0.01f && far < sight.Range && Vector3.Dot(to / far, Ahead(at)) > MathF.Cos(sight.Angle) &&
                    queries.Raycast(at.Translation + Vector3.UnitY * EyeHeight, to / far, far) is null;
                if (sight.Sees) sight.Place = thief.Translation;
                row.Set(Sight, sight);
            });
        });

    private static readonly SystemDefinition GoalSystem = SystemDefinition.Define(
        "watch.goal",
        on: CoreSchedules.Update,
        after: [StateTreePlugin.StepSystemId],
        paramsMap: new()
        {
            ["going"] = SystemParam.Query([QueryTerm.Write(Goal), QueryTerm.Write(NavComponents.NavAgent), QueryTerm.Write(Route), QueryTerm.Read(Sight)]),
        },
        run: static ctx => ctx.Query("going").ForEach(static (_, row) =>
        {
            var goal = row.Get(Goal);
            if (goal.LastSeen)
            {
                var place = row.Get(Sight).Place;
                row.SetField(NavComponents.NavAgent, "target", new[] { place.X, place.Y, place.Z });
                return;
            }
            if (goal.Set) return;
            row.Set(Goal, goal with { Set = true });
            var points = row.GetField<object[]>(Route, "points");
            var next = row.GetField<uint>(Route, "next") % (uint)points.Length;
            row.SetField(Route, "next", next + 1);
            row.SetField(NavComponents.NavAgent, "target", points[next]);
        }));

    private static readonly SystemDefinition FaceSystem = SystemDefinition.Define(
        "watch.face",
        on: CoreSchedules.Update,
        after: ["watch.goal"],
        paramsMap: new()
        {
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["going"] = SystemParam.Query([QueryTerm.Read(NavComponents.NavAgentState), QueryTerm.Write(Transform)]),
            ["turning"] = SystemParam.Query([QueryTerm.Read(TurnComponent.Definition), QueryTerm.Write(Transform)]),
        },
        run: static ctx =>
        {
            var dt = ctx.Resource<TimeData>("time").Dt;
            ctx.Query("going").ForEach((_, row) =>
            {
                if (row.GetField<string>(NavComponents.NavAgentState, "status") != "moving") return;
                var at = row.Get(Transform);
                row.Set(Transform, Turned(at, OffAhead(at, new Vector3(row.GetField<float[]>(NavComponents.NavAgentState, "nextWaypoint")) - at.Translation), 6 * dt));
            });
            ctx.Query("turning").ForEach((_, row) => row.Set(Transform, Turned(row.Get(Transform), MathF.PI, row.Get(TurnComponent.Definition).Speed * dt)));
        });

    private static readonly SystemDefinition LampSystem = SystemDefinition.Define(
        "watch.lamp",
        on: CoreSchedules.Update,
        after: [StateTreePlugin.StepSystemId],
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["lamps"] = SystemParam.Query([QueryTerm.Write(LightingComponents.SpotLight), QueryTerm.Read(CoreComponents.ChildOf)], new QueryFilter(With: [Lamp])),
        },
        run: static ctx =>
        {
            var world = ctx.World;
            ctx.Query("lamps").ForEach((_, row) =>
            {
                if (world.Get(row.GetField<Entity>(CoreComponents.ChildOf, "parent"), Lantern) is { } lantern) row.SetField(LightingComponents.SpotLight, "color", lantern["color"]!);
            });
        });

    private static readonly SystemDefinition RulesSystem = SystemDefinition.Define(
        "watch.rules",
        on: CoreSchedules.Update,
        after: ["watch.goal"],
        paramsMap: new()
        {
            ["thieves"] = SystemParam.Query([QueryTerm.Write(Transform)], new QueryFilter(With: [Thief])),
            ["relics"] = SystemParam.Query([QueryTerm.Write(RelicComponent.Definition), QueryTerm.Write(Transform)]),
            ["guards"] = SystemParam.Query([QueryTerm.Write(Sight)]),
            ["caught"] = SystemParam.Query([QueryTerm.Write(CaughtComponent.Definition)]),
            ["events"] = SystemParam.WriteMessages(StateTreePlugin.Event),
            ["screen"] = SystemParam.Screen(),
        },
        run: static ctx =>
        {
            var again = false;
            ctx.Query("caught").ForEach((_, row) =>
            {
                again |= !row.Get(CaughtComponent.Definition).Done;
                row.Set(CaughtComponent.Definition, new CaughtComponent { Done = true });
            });
            var thief = Vector3.Zero;
            ctx.Query("thieves").ForEach((_, row) =>
            {
                if (again) row.Set(Transform, row.Get(Transform) with { Translation = Gate });
                thief = row.Get(Transform).Translation;
            });
            string? said = again ? "Caught! Try again." : null;
            ctx.Query("relics").ForEach((_, row) =>
            {
                var taken = row.Get(RelicComponent.Definition).Taken && !again;
                if (taken && Vector3.Distance(thief, Gate) < Reach)
                {
                    taken = false;
                    said = "You got away with it!";
                }
                else if (!taken && Vector3.Distance(thief, Pedestal) < Reach)
                {
                    taken = true;
                    said = "The alarm!";
                    // The guard hears it. What he does about it is up to the state he is in.
                    ctx.Query("guards").ForEach((guard, sight) =>
                    {
                        sight.Set(Sight, sight.Get(Sight) with { Place = Pedestal });
                        ctx.MessagesWriter("events").Write(new Dictionary<string, object?> { ["entity"] = guard, ["name"] = "alarm" });
                    });
                }
                row.Set(RelicComponent.Definition, new RelicComponent { Taken = taken });
                row.Set(Transform, row.Get(Transform) with { Translation = taken ? thief + Vector3.UnitY * 2.5f : Pedestal + Vector3.UnitY * 0.7f });
            });
            if (said is not null) ctx.Screen.Print(said, new ScreenPrintOptions { Key = "watch.said", Duration = Optional<double?>.Some(2.5), Color = new ScreenColor(1f, 0.86f, 0.5f) });
            ctx.Screen.Print("WASD or arrows: steal the relic and bring it back to the green mat", new ScreenPrintOptions { Key = "watch.keys", Duration = Optional<double?>.Some(0.0) });
        });

    /// <summary>
    /// Tells the bodies what they do. The gait follows from how far somebody got in this Step, so it fits every speed that a
    /// state sets, and a guard who is stuck stands still.
    /// </summary>
    private static readonly SystemDefinition AnimateSystem = SystemDefinition.Define(
        "watch.animate",
        on: CoreSchedules.Update,
        after: ["watch.rules", "watch.face"],
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["relics"] = SystemParam.Query([QueryTerm.Read(RelicComponent.Definition)]),
            ["bodies"] = SystemParam.Query([QueryTerm.Write(Stride), QueryTerm.Write(AnimationComponents.AnimationController), QueryTerm.Read(Transform)]),
        },
        run: static ctx =>
        {
            var (world, dt) = (ctx.World, ctx.Resource<TimeData>("time").Dt);
            if (dt <= 0f) return;
            var taken = false;
            ctx.Query("relics").ForEach((_, row) => taken |= row.Get(RelicComponent.Definition).Taken);
            ctx.Query("bodies").ForEach((body, row) =>
            {
                var (stride, at, graph) = (row.Get(Stride), row.Get(Transform).Translation, row.Get(AnimationComponents.AnimationController));
                // Whoever is set back to the gate has not run there.
                var speed = MathF.Min(Vector3.Distance(at, stride.Last) / dt, 4f);
                stride = new StrideComponent { Last = at, Speed = float.Lerp(stride.Speed, speed, 1f - MathF.Exp(-12f * dt)) };
                var doing = world.Get(body, Thief) is not null
                    ? graph.GetParam(Doing) + Math.Clamp((taken ? 1f : 0f) - graph.GetParam(Doing), -6f * dt, 6f * dt)
                    : world.TryGet(body, TurnComponent.Definition, out _) ? 1f : 0f;
                row.Set(Stride, stride);
                row.Set(AnimationComponents.AnimationController, graph.WithParam(Speed, stride.Speed).WithParam(Doing, doing));
            });
        });

    /// <summary>How far to the left of where somebody looks a direction is, in radians.</summary>
    private static float OffAhead(in TransformData at, Vector3 to)
    {
        var ahead = Ahead(at);
        return MathF.IEEERemainder(MathF.Atan2(-to.X, -to.Z) - MathF.Atan2(-ahead.X, -ahead.Z), MathF.Tau);
    }

    private static TransformData Turned(in TransformData at, float angle, float most)
    {
        var next = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitY, Math.Clamp(angle, -most, most)) * TurnOf(at));
        return at with { Rotation = new Vector4(next.X, next.Y, next.Z, next.W) };
    }

    private static Quaternion TurnOf(in TransformData at) => new(at.Rotation.X, at.Rotation.Y, at.Rotation.Z, at.Rotation.W);

    private static Vector3 Ahead(in TransformData at) => Vector3.Transform(-Vector3.UnitZ, TurnOf(at));

    public static IPlugin CreatePlugin() => new PluginDefinition(
        "watch",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 960, ["height"] = 540 }),
            RenderPlugins.Default, InputPlugin.Instance, NavPlugin.Instance, StateTreePlugin.Instance,
            PluginRef.From(JoltPhysicsPlugin.Instance, new JsonObject { ["workerThreads"] = 0 }),
        ],
        register:
        [
            Thief, Route, Lantern, Lamp, RelicComponent.Definition, Sight, GoalComponent.Definition, TurnComponent.Definition, CaughtComponent.Definition, Stride,
            BakeSystem, WalkSystem, SeeSystem, GoalSystem, FaceSystem, LampSystem, RulesSystem, AnimateSystem,
        ],
        startSync: static (ctx, _) =>
        {
            var actions = ctx.World.GetObjectResource<InputActionsStore>(InputPlugin.InputActions)!;
            actions.Bind("walk.x", [new KeyBinding("KeyD"), new KeyBinding("ArrowRight"), new KeyBinding("KeyA", -1), new KeyBinding("ArrowLeft", -1), new GamepadAxisBinding(GamepadAxis.LeftX)]);
            actions.Bind("walk.z", [new KeyBinding("KeyS"), new KeyBinding("ArrowDown"), new KeyBinding("KeyW", -1), new KeyBinding("ArrowUp", -1), new GamepadAxisBinding(GamepadAxis.LeftY)]);
            actions.BindAxis2d("walk", new Axis2dBinding("walk.x", "walk.z"));
            ctx.World.InsertObjectResource(SceneLightingResources.SceneLighting, new Lighting([0.4f, 1f, 0.5f], [0.25f, 0.32f, 0.5f], [0.10f, 0.13f, 0.22f], [0.05f, 0.05f, 0.07f]));
        });
}

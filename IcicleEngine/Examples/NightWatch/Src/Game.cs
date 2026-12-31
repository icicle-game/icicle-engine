using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Cutscenes;
using Icicle.Physics;
using Icicle.Physics.Nav;
using Icicle.Render;

[IcicleComponent("watch.Thief")]
public partial struct Thief;

[IcicleComponent("watch.Relic")]
public partial struct Relic
{
    public bool Taken;

    /// <summary>The Cutscene that shows what the first theft sets off.</summary>
    public Entity Alarm;
    public bool Shown;
}

/// <summary>The places of a round, and which comes next.</summary>
[IcicleComponent("watch.Route")]
public partial struct Route
{
    public RoutePoints Points;
    public uint Next;
}

[InlineArray(Count)]
public struct RoutePoints
{
    public const int Count = 4;
    private Vector3 _first;
}

/// <summary>What a guard sees: nothing behind a wall, too far off, or outside the angle to either side.</summary>
[IcicleComponent("watch.Sight")]
public partial struct Sight
{
    public Entity Thief;
    public float Range = 8f;
    public float Angle = 0.6f;
    public bool Sees;

    /// <summary>Where the thief was last seen or heard.</summary>
    public Vector3 Place;
}

/// <summary>How fast somebody really moves, whoever moves him.</summary>
[IcicleComponent("watch.Stride")]
public partial struct Stride
{
    public Vector3 Last;
    public float Speed;
}

[IcicleComponent("watch.Lamp")]
public partial struct Lamp;

// The states of the tree give the rest.

/// <summary>Where the guard goes: to the next place of his round, or to where the thief was last seen or heard.</summary>
[IcicleComponent("watch.Goal")]
public partial struct Goal
{
    public bool LastSeen;
    public bool Set;
}

/// <summary>Turns on the spot, in radians per second.</summary>
[IcicleComponent("watch.Turn")]
public partial struct Turn
{
    public float Speed;
}

/// <summary>The color of the lamp that the guard carries.</summary>
[IcicleComponent("watch.Lantern")]
public partial struct Lantern
{
    [IcicleField(Color = true)] public Vector3 Color;
}

/// <summary>The thief is caught, and starts again.</summary>
[IcicleComponent("watch.Caught")]
public partial struct Caught
{
    public bool Done;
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

    private static readonly SystemDefinition BakeSystem = SystemDefinition.Define(
        "watch.bake",
        on: CoreSchedules.First,
        run: static (World world, NavMeshStore store, Query<With<Collider>> walls) =>
        {
            if (store.Mesh is null && walls.Any()) NavPlugin.BakeFromWorld(world);
        });

    private static readonly SystemDefinition WalkSystem = SystemDefinition.Define(
        "watch.walk",
        on: CoreSchedules.Update,
        before: [StateTreePlugin.StepSystemId],
        run: static (InputStateStore input, CutsceneNow now, TimeData time, NavMeshStore store, Query<Mut<Transform>, With<Thief>> thieves) =>
        {
            var (x, z) = input.Axis2d("walk");
            if (now.Playing || (x, z) == (0.0, 0.0) || store.Mesh is not { } mesh) return;
            var step = new Vector3((float)x, 0, (float)z) * ThiefSpeed * time.Dt;
            foreach (var (at, _) in thieves)
            {
                // The walkable ground ends before the walls, so the nearest point on it slides along them.
                var to = at.Value.Translation + step;
                if (mesh.NearestPoint(to.X, to.Y, to.Z) is { } on)
                    at.Value = Turned(at.Value, OffAhead(at.Value, step), 14 * time.Dt) with { Translation = new Vector3(on.X, 0, on.Z) };
            }
        });

    private static readonly SystemDefinition SeeSystem = SystemDefinition.Define(
        "watch.see",
        on: CoreSchedules.Update,
        after: ["watch.walk"],
        before: [StateTreePlugin.StepSystemId],
        run: static (PhysicsQueries queries, Query<Mut<Sight>, Transform> guards, Query<Transform> places) =>
        {
            foreach (var (row, at) in guards)
            {
                var sight = row.Value;
                if (!places.TryGet(sight.Thief, out var thief)) continue;
                var to = thief.Translation - at.Translation;
                var far = to.Length();
                sight.Sees = far > 0.01f && far < sight.Range && Vector3.Dot(to / far, Ahead(at)) > SimMath.Cos(sight.Angle) &&
                    queries.Raycast(at.Translation + Vector3.UnitY * EyeHeight, to / far, far) is null;
                if (sight.Sees) sight.Place = thief.Translation;
                row.Value = sight;
            }
        });

    private static readonly SystemDefinition GoalSystem = SystemDefinition.Define(
        "watch.goal",
        on: CoreSchedules.Update,
        after: [StateTreePlugin.StepSystemId],
        run: static (Query<Mut<Goal>, Mut<NavAgent>, Mut<Route>, Sight> going) =>
        {
            foreach (var (goal, agent, route, sight) in going)
            {
                if (goal.Value.LastSeen)
                {
                    agent.Value = agent.Value with { Target = sight.Place };
                    continue;
                }
                if (goal.Value.Set) continue;
                goal.Value = goal.Value with { Set = true };
                var next = route.Value.Next % RoutePoints.Count;
                agent.Value = agent.Value with { Target = route.Value.Points[(int)next] };
                route.Value = route.Value with { Next = next + 1 };
            }
        });

    private static readonly SystemDefinition FaceSystem = SystemDefinition.Define(
        "watch.face",
        on: CoreSchedules.Update,
        after: ["watch.goal"],
        run: static (TimeData time, Query<NavAgentState, Mut<Transform>> going, Query<Turn, Mut<Transform>> turning) =>
        {
            foreach (var (agent, at) in going)
            {
                if (agent.Status == NavAgentStatus.Moving)
                    at.Value = Turned(at.Value, OffAhead(at.Value, agent.NextWaypoint - at.Value.Translation), 6 * time.Dt);
            }
            foreach (var (turn, at) in turning) at.Value = Turned(at.Value, MathF.PI, turn.Speed * time.Dt);
        });

    private static readonly SystemDefinition LampSystem = SystemDefinition.Define(
        "watch.lamp",
        on: CoreSchedules.Update,
        after: [StateTreePlugin.StepSystemId],
        run: static (Query<Mut<SpotLight>, ChildOf, With<Lamp>> lamps, Query<Lantern> lanterns) =>
        {
            foreach (var (light, guard, _) in lamps)
            {
                if (lanterns.TryGet(guard.Parent, out var lantern)) light.Value = light.Value with { Color = lantern.Color };
            }
        });

    private static readonly SystemDefinition RulesSystem = SystemDefinition.Define(
        "watch.rules",
        on: CoreSchedules.Update,
        after: ["watch.goal"],
        run: static (Query<Mut<Transform>, With<Thief>> thieves, Query<Mut<Relic>, Mut<Transform>> relics, Query<Mut<Sight>> guards, Query<Mut<Caught>> catches,
            CutsceneNow now, MessageWriter<PlayCutscene> plays, MessageWriter<StateTreeEvent> events, ScreenPrinter screen) =>
        {
            var again = false;
            foreach (Mut<Caught> caught in catches)
            {
                again |= !caught.Value.Done;
                caught.Value = new Caught { Done = true };
            }
            var thief = Vector3.Zero;
            foreach (var (at, _) in thieves)
            {
                if (again) at.Value = at.Value with { Translation = Gate };
                thief = at.Value.Translation;
            }
            string? said = again ? "Caught! Try again." : null;
            foreach (var (relic, at) in relics)
            {
                var taken = relic.Value.Taken && !again;
                if (taken && Vector3.Distance(thief, Gate) < Reach)
                {
                    taken = false;
                    said = "You got away with it!";
                }
                else if (!taken && Vector3.Distance(thief, Pedestal) < Reach)
                {
                    taken = true;
                    said = "The alarm!";
                    if (relic.Value.Shown) Alarm(guards, events);
                    else plays.Write(new PlayCutscene { Cutscene = relic.Value.Alarm });
                    relic.Value = relic.Value with { Shown = true };
                }
                relic.Value = relic.Value with { Taken = taken };
                at.Value = at.Value with { Translation = taken ? thief + Vector3.UnitY * 2.5f : Pedestal + Vector3.UnitY * 0.7f };
            }
            if (said is not null) screen.Print(said, key: "watch.said", seconds: 2.5, color: new ScreenColor(1f, 0.86f, 0.5f));
            screen.Print(now.Playing ? "Esc: skip" : "WASD or arrows: steal the relic and bring it back to the green mat", key: "watch.keys", seconds: 0);
        });

    /// <summary>The first alarm: the guard sets off when the Cutscene says so, which it also does when the player skips it.</summary>
    private static readonly SystemDefinition AlarmSystem = SystemDefinition.Define(
        "watch.alarm",
        on: CoreSchedules.Update,
        after: ["watch.rules"],
        run: static (InputStateStore input, CutsceneNow now, MessageReader<CutsceneEvent> told, Query<Mut<Sight>> guards,
            MessageWriter<StateTreeEvent> events, MessageWriter<SkipCutscene> skips) =>
        {
            if (now.Playing && input.JustPressed("skip")) skips.Write(new SkipCutscene());
            foreach (var e in told)
            {
                if (e.Name == "alarm") Alarm(guards, events);
            }
        });

    /// <summary>The guards hear where it rings. What they do about it is up to the state they are in.</summary>
    private static void Alarm(Query<Mut<Sight>> guards, MessageWriter<StateTreeEvent> events)
    {
        foreach (var (guard, sight) in guards)
        {
            sight.Value = sight.Value with { Place = Pedestal };
            events.Write(new StateTreeEvent { Entity = guard, Name = "alarm" });
        }
    }

    /// <summary>
    /// Tells the bodies what they do. The gait follows from how far somebody got in this Step, so it fits every speed that a
    /// state sets, and a guard who is stuck stands still.
    /// </summary>
    private static readonly SystemDefinition AnimateSystem = SystemDefinition.Define(
        "watch.animate",
        on: CoreSchedules.Update,
        after: ["watch.rules", "watch.face"],
        run: static (TimeData time, Query<Relic> relics, Query<Mut<Stride>, Mut<AnimationController>, Transform, Opt<Thief>, Opt<Turn>> bodies) =>
        {
            var dt = time.Dt;
            if (dt <= 0f) return;
            var taken = false;
            foreach (Relic relic in relics) taken |= relic.Taken;
            foreach (var (stride, graph, at, thief, turn) in bodies)
            {
                // Whoever is set back to the gate has not run there.
                var speed = MathF.Min(Vector3.Distance(at.Translation, stride.Value.Last) / dt, 4f);
                speed = SimMath.Lerp(stride.Value.Speed, speed, 1f - SimMath.Exp(-12f * dt));
                stride.Value = new Stride { Last = at.Translation, Speed = speed };
                var doing = turn.HasValue ? 1f : 0f;
                if (thief.HasValue)
                {
                    doing = graph.Value.GetParam(Doing);
                    doing += Math.Clamp((taken ? 1f : 0f) - doing, -6f * dt, 6f * dt);
                }
                graph.Value = graph.Value.WithParam(Speed, speed).WithParam(Doing, doing);
            }
        });

    /// <summary>How far to the left of where somebody looks a direction is, in radians.</summary>
    private static float OffAhead(in Transform at, Vector3 to)
    {
        var ahead = Ahead(at);
        return MathF.IEEERemainder(SimMath.Atan2(-to.X, -to.Z) - SimMath.Atan2(-ahead.X, -ahead.Z), MathF.Tau);
    }

    private static Transform Turned(in Transform at, float angle, float most) => at with
    {
        Rotation = Quaternion.Normalize(SimMath.AxisAngle(Vector3.UnitY, Math.Clamp(angle, -most, most)) * at.Rotation),
    };

    private static Vector3 Ahead(in Transform at) => Vector3.Transform(-Vector3.UnitZ, at.Rotation);

    public static IPlugin CreatePlugin() => new PluginDefinition(
        "watch",
        register:
        [
            Thief.Definition, Relic.Definition, Route.Definition, Sight.Definition, Stride.Definition, Lamp.Definition,
            Goal.Definition, Turn.Definition, Lantern.Definition, Caught.Definition,
            BakeSystem, WalkSystem, SeeSystem, GoalSystem, FaceSystem, LampSystem, RulesSystem, AlarmSystem, AnimateSystem,
        ],
        startSync: static (ctx, _) =>
        {
            var actions = ctx.World.Resource<InputActionsStore>();
            actions.Bind("walk.x", [new KeyBinding("KeyD"), new KeyBinding("ArrowRight"), new KeyBinding("KeyA", -1), new KeyBinding("ArrowLeft", -1), new GamepadAxisBinding(GamepadAxis.LeftX)]);
            actions.Bind("walk.z", [new KeyBinding("KeyS"), new KeyBinding("ArrowDown"), new KeyBinding("KeyW", -1), new KeyBinding("ArrowUp", -1), new GamepadAxisBinding(GamepadAxis.LeftY)]);
            actions.BindAxis2d("walk", new Axis2dBinding("walk.x", "walk.z"));
            actions.Bind("skip", [new KeyBinding("Escape"), new GamepadButtonBinding(GamepadButton.B)]);
            ctx.World.SetResource(new Lighting([0.4f, 1f, 0.5f], [0.25f, 0.32f, 0.5f], [0.10f, 0.13f, 0.22f], [0.05f, 0.05f, 0.07f]));
        });
}

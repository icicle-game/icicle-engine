using System.Numerics;
using Icicle.Animation;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Where an Entity is in the world, for one that is scaled the same along all axes. Plain arithmetic, so that every machine gets the same bits.</summary>
internal readonly record struct Placement(Vector3 Position, Quaternion Rotation, float Scale)
{
    /// <summary>A point given in the space of the Entity.</summary>
    public Vector3 Point(Vector3 local) => Position + Rotate(Rotation, local * Scale);

    /// <summary>The same place in the space of this one.</summary>
    public (Vector3 Position, Quaternion Rotation) Under(Vector3 position, Quaternion rotation)
    {
        var back = Quaternion.Conjugate(Rotation);
        return (Rotate(back, position - Position) / Scale, TransformMath.MultiplyRotations(back, rotation));
    }

    /// <summary>By the Transforms of the Entity and its parents, which are right also before GlobalTransform is.</summary>
    public static Placement Of(World world, Entity entity)
    {
        var place = new Placement(Vector3.Zero, Quaternion.Identity, 1f);
        for (Entity? at = entity; at is { } e; at = world.TryGet(e, out ChildOf child) ? child.Parent : null)
        {
            if (!world.TryGet(e, out Transform local)) continue;
            var scale = local.Scale;
            if (!(scale.X > 0f && MathF.Abs(scale.Y - scale.X) <= 0.001f * scale.X && MathF.Abs(scale.Z - scale.X) <= 0.001f * scale.X))
                throw new InvalidOperationException($"A figure with a Ragdoll needs the same scale along all axes, but Entity {e} has {scale}.");
            var turn = Unit(local.Rotation);
            place = new Placement(
                local.Translation + Rotate(turn, place.Position * scale.X),
                TransformMath.MultiplyRotations(turn, place.Rotation),
                place.Scale * scale.X);
        }
        return place;
    }

    public static Vector3 Rotate(Quaternion q, Vector3 v)
    {
        var (tx, ty, tz) = (2f * (q.Y * v.Z - q.Z * v.Y), 2f * (q.Z * v.X - q.X * v.Z), 2f * (q.X * v.Y - q.Y * v.X));
        return new Vector3(
            v.X + q.W * tx + (q.Y * tz - q.Z * ty),
            v.Y + q.W * ty + (q.Z * tx - q.X * tz),
            v.Z + q.W * tz + (q.X * ty - q.Y * tx));
    }

    public static Quaternion Unit(Quaternion q)
    {
        var length = MathF.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W);
        return length > 1e-6f ? new Quaternion(q.X / length, q.Y / length, q.Z / length, q.W / length) : Quaternion.Identity;
    }

    public static Vector3 Cross(Vector3 a, Vector3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    public static float Length(Vector3 v) => MathF.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);

    /// <summary>The short way from one rotation to the other.</summary>
    public static Quaternion Mix(Quaternion from, Quaternion to, float share)
    {
        if (share == 0f) return from;
        var sign = from.X * to.X + from.Y * to.Y + from.Z * to.Z + from.W * to.W < 0f ? -share : share;
        var rest = 1f - share;
        return Unit(new Quaternion(from.X * rest + to.X * sign, from.Y * rest + to.Y * sign, from.Z * rest + to.Z * sign, from.W * rest + to.W * sign));
    }
}

/// <summary>A Joint of a figure that is limp, or on its way back to its animation.</summary>
internal sealed class LimpPart
{
    public required Entity Joint;
    /// <summary>The part it hangs on; null for the one the figure hangs on.</summary>
    public required LimpPart? Parent;
    public required RagdollPart Data;

    /// <summary>The body in the space of the Joint: the middle of the capsule in meters of the world, and the rotation that lays Y along it.</summary>
    public Vector3 Center;
    public Quaternion Along;
    public QueryShape Shape;

    /// <summary>Where the Joint is shown.</summary>
    public Vector3 Position;
    public Quaternion Rotation;

    /// <summary>The local pose at the moment the figure was let go.</summary>
    public Vector3 HeldTranslation;
    public Quaternion HeldRotation;

    /// <summary>The local pose without the Ragdoll, for a Joint that no animation writes, and what the Ragdoll wrote last.</summary>
    public Transform Own;
    public Transform Written;

    /// <summary>All that changes after the figure was made.</summary>
    public (Vector3, Quaternion, Vector3, Quaternion, Transform, Transform) Now
    {
        get => (Position, Rotation, HeldTranslation, HeldRotation, Own, Written);
        set => (Position, Rotation, HeldTranslation, HeldRotation, Own, Written) = value;
    }
}

internal sealed class LimpFigure
{
    public required LimpPart[] Parts;
    public required Entity Character;
    public required Ragdoll Settings;
    public bool IsReleased;
    public float Weight = 1f;
}

/// <summary>The figures that a Ragdoll moves now, by the Entity of the Ragdoll.</summary>
internal sealed class LimpFigures : IResource<LimpFigures>, IGoesBack
{
    public static ResourceDefinition<LimpFigures> Definition { get; } = ResourceDefinition.DefineObject<LimpFigures>("icicle.ragdoll.figures", state: false);

    // In the order of the Entities whatever came and went: a figure that rides on another is posed by where that one lies.
    public SortedList<Entity, LimpFigure> All { get; } = new(Comparer<Entity>.Create(static (a, b) => a.Raw.CompareTo(b.Raw)));
    public List<Entity> Work { get; } = [];

    private sealed record Was(Entity Owner, LimpFigure Figure, Ragdoll Settings, bool IsReleased, float Weight, (Vector3, Quaternion, Vector3, Quaternion, Transform, Transform)[] Parts);

    object IGoesBack.Capture() => All.Select(static entry =>
        new Was(entry.Key, entry.Value, entry.Value.Settings, entry.Value.IsReleased, entry.Value.Weight, [.. entry.Value.Parts.Select(static part => part.Now)])).ToArray();

    void IGoesBack.GoBack(object image)
    {
        All.Clear();
        foreach (var was in (Was[])image)
        {
            var figure = was.Figure;
            (figure.Settings, figure.IsReleased, figure.Weight) = (was.Settings, was.IsReleased, was.Weight);
            for (var i = 0; i < figure.Parts.Length; i++) figure.Parts[i].Now = was.Parts[i];
            All.Add(was.Owner, figure);
        }
    }
}

/// <summary>
/// The Systems of <see cref="RagdollPlugin"/>: the first makes bodies and joints of a figure that goes limp, before physics steps; the second reads
/// where the bodies went; the third writes the Joints, as the last that changes a pose by the World around the figure.
/// </summary>
internal static class RagdollSteps
{
    public const string SyncSystemId = "icicle.ragdoll.sync";
    public const string ReadSystemId = "icicle.ragdoll.read";
    public const string PoseSystemId = "icicle.ragdoll.pose";

    public static SystemDefinition SyncSystem { get; } = SystemDefinition.Define(
        SyncSystemId,
        on: CoreSchedules.FixedUpdate,
        @in: [PhysicsPlugin.PhysicsSetId],
        before: [PhysicsStep.PrepareSystemId],
        run: static (ResMut<LimpFigures> limp, ResMut<PhysicsSyncState> sync, ResMut<PhysicsQueries> physics, Hierarchy hierarchy,
            Query<Ragdoll> ragdolls, Query<Mut<Ragdoll>> settings, Query<RagdollPart> parts, Query<Mut<Velocity>, Mut<StepPoses>> moving,
            Query<Transform, Opt<ChildOf>> places, Query<CharacterController> characters) =>
        {
            var figures = limp.Value;
            var work = figures.Work;
            work.Clear();
            foreach (var (owner, ragdoll) in ragdolls)
            {
                if (ragdoll.Limp ? !IsUpToDate(figures, owner, ragdoll, parts) : figures.All.TryGetValue(owner, out var lying) && !lying.IsReleased) work.Add(owner);
            }
            foreach (var owner in figures.All.Keys)
            {
                if (!ragdolls.Has(owner)) work.Add(owner);
            }
            var state = sync.Value;
            state.LimpCharacters.Clear();
            if (work.Count == 0 && figures.All.Count == 0) return;

            var world = (World)hierarchy;
            var bodies = (PhysicsWorld)physics.Value;
            work.Sort(static (a, b) => a.Raw.CompareTo(b.Raw));
            foreach (var owner in work)
            {
                figures.All.Remove(owner, out var before);
                if (before is { IsReleased: false })
                {
                    foreach (var part in before.Parts) bodies.DestroyBody(part.Joint);
                    state.RagdollsChanged = true;
                }
                if (!ragdolls.TryGet(owner, out var ragdoll)) continue;
                if (ragdoll.Limp)
                {
                    figures.All[owner] = GoLimp(world, bodies, owner, ragdoll, before, moving, characters);
                    state.RagdollsChanged = true;
                }
                else
                {
                    LetGo(world, before!, ragdoll, moving);
                    figures.All[owner] = before!;
                    if (!before!.Character.IsNone) state.Teleports.Request(before.Character);
                }
            }

            foreach (var (owner, figure) in figures.All)
            {
                if (figure.IsReleased) continue;
                if (!figure.Character.IsNone)
                {
                    state.LimpCharacters.Add(figure.Character);
                    // It is not moved by physics, so it is shown where its Transform says.
                    state.Teleports.Request(figure.Character);
                }
                if (!ragdolls.TryGet(owner, out var ragdoll) || ragdoll.Velocity == Vector3.Zero) continue;
                foreach (var part in figure.Parts)
                {
                    if (!moving.TryGet(part.Joint, out var velocity, out _)) continue;
                    velocity.Value = velocity.Value with { Linear = velocity.Value.Linear + ragdoll.Velocity };
                    bodies.SetBodyVelocity(part.Joint, velocity.Value.Linear, velocity.Value.Angular);
                }
                if (settings.TryGet(owner, out var written)) written.Value = ragdoll with { Velocity = Vector3.Zero };
            }
        });

    /// <summary>False for a figure that has to be made, or made again because a part is gone or was changed.</summary>
    private static bool IsUpToDate(LimpFigures figures, Entity owner, in Ragdoll ragdoll, Query<RagdollPart> parts)
    {
        if (!figures.All.TryGetValue(owner, out var figure) || figure.IsReleased) return false;
        if (figure.Settings.Friction != ragdoll.Friction || figure.Settings.Layers != ragdoll.Layers || figure.Settings.Mask != ragdoll.Mask) return false;
        foreach (var part in figure.Parts)
        {
            if (!parts.TryGet(part.Joint, out var data) || data != part.Data) return false;
        }
        return true;
    }

    private static LimpFigure GoLimp(
        World world, PhysicsWorld bodies, Entity owner, in Ragdoll ragdoll, LimpFigure? before, Query<Mut<Velocity>, Mut<StepPoses>> moving, Query<CharacterController> characters)
    {
        var parts = new List<LimpPart>();
        Collect(world, owner, null, parts);
        var roots = parts.Where(static part => part.Parent is null).Take(2).ToArray();
        if (roots.Length == 0) throw new InvalidOperationException($"Ragdoll {owner} has no Joint with a RagdollPart below it.");
        if (roots.Length == 2)
            throw new InvalidOperationException($"Ragdoll {owner} needs one RagdollPart that all others hang on, but both {roots[0].Joint} and {roots[1].Joint} hang on none.");

        var surface = new SurfaceMaterial(0.6f, 0f, 1000f, new CollisionLayers(ragdoll.Layers, ragdoll.Mask));
        foreach (var part in parts)
        {
            var data = part.Data;
            Check(part);
            var place = Placement.Of(world, part.Joint);
            (part.Position, part.Rotation) = (place.Position, place.Rotation);
            part.Along = AlongY(Direction(data));
            part.Center = (data.From + data.To) * (0.5f * place.Scale);
            part.Shape = QueryShape.Capsule(data.Radius * place.Scale, Placement.Length(data.To - data.From) * 0.5f * place.Scale);

            // A Joint without an animation keeps its own pose while the Ragdoll is on it, also when it falls again on its way up.
            part.Own = part.Written = world.Get<Transform>(part.Joint);
            if (before?.Parts.FirstOrDefault(p => p.Joint == part.Joint) is { } last && last.Written == part.Own) part.Own = last.Own;

            if (!moving.TryGet(part.Joint, out var velocity, out var poses)) continue;
            poses.Value = new StepPoses { PreviousTranslation = part.Position, PreviousRotation = part.Rotation, Translation = part.Position, Rotation = part.Rotation };
            var handle = bodies.CreateBody(part.Joint, new RigidBodyDesc(
                RigidBodyKind.Dynamic,
                IsPlanar: false,
                part.Position + Placement.Rotate(part.Rotation, part.Center),
                TransformMath.MultiplyRotations(part.Rotation, part.Along),
                velocity.Value.Linear,
                velocity.Value.Angular,
                data.Mass,
                RigidBodyFlags.CanSleep,
                BodyDynamicProperties.Default,
                surface,
                part.Shape));
            if (handle == PhysicsConstants.NoBodyHandle)
                throw new InvalidOperationException($"The Physics World has no room for the RagdollPart of {part.Joint}.");
        }
        foreach (var part in parts)
        {
            if (part.Parent is { } parent) Join(bodies, parent, part, ragdoll.Friction);
        }

        var character = Entity.None;
        for (Entity? at = owner; at is { } e && character.IsNone; at = world.TryGet(e, out ChildOf child) ? child.Parent : null)
        {
            if (characters.Has(e)) character = e;
        }
        return new LimpFigure { Parts = [.. parts], Character = character, Settings = ragdoll };
    }

    /// <summary>The parts below <paramref name="entity"/>, each after the one it hangs on. A figure with a Ragdoll of its own, such as a rider, is not part of this one.</summary>
    private static void Collect(World world, Entity entity, LimpPart? parent, List<LimpPart> parts)
    {
        if (world.TryGet(entity, out RagdollPart data)) parts.Add(parent = new LimpPart { Joint = entity, Parent = parent, Data = data });
        for (var child = world.FirstChild(entity); child is { } below; child = world.NextSibling(below))
        {
            if (!world.Has<Ragdoll>(below)) Collect(world, below, parent, parts);
        }
    }

    private static void Check(LimpPart limp)
    {
        var (joint, part) = (limp.Joint, limp.Data);
        void Require(bool holds, string what)
        {
            if (!holds) throw new InvalidOperationException($"The RagdollPart of {joint} {what}.");
        }
        JointPose.RequireFinite("RagdollPart", joint, "from", part.From);
        JointPose.RequireFinite("RagdollPart", joint, "to", part.To);
        JointPose.RequireFinite("RagdollPart", joint, "limit", part.BendMin, part.BendMax, part.Side, part.Twist);
        Require(part.Mass > 0f && float.IsFinite(part.Mass), "needs a mass above 0");
        Require(part.Radius > 0f && float.IsFinite(part.Radius), "needs a radius above 0");
        if (limp.Parent is null) return;
        Require(part.BendMin <= part.BendMax, "has a bendMin above its bendMax");
        Require(Placement.Length(Placement.Cross(Direction(part), part.Axis)) > 1e-3f, "has an axis that runs along its length, or none");
    }

    /// <summary>The direction of a part. A ball has none of its own, so the one away from its Joint counts.</summary>
    private static Vector3 Direction(in RagdollPart part)
    {
        var along = part.To - part.From;
        if (Placement.Length(along) < 1e-4f) along = part.To;
        var length = Placement.Length(along);
        return length < 1e-4f ? Vector3.UnitY : along / length;
    }

    /// <summary>The rotation that brings Y to <paramref name="direction"/>.</summary>
    private static Quaternion AlongY(Vector3 direction) =>
        direction.Y < -0.99999f ? new Quaternion(1f, 0f, 0f, 0f) : Placement.Unit(new Quaternion(direction.Z, 0f, -direction.X, 1f + direction.Y));

    private static void Join(PhysicsWorld bodies, LimpPart parent, LimpPart part, float friction)
    {
        var data = part.Data;
        var length = Direction(data);
        var axis = Placement.Cross(length, Placement.Cross(data.Axis, length));
        axis /= Placement.Length(axis);
        // The solver only knows limits that are the same both ways, so the joint counts from the middle of the bend.
        var middle = Placement.Rotate(SimMath.AxisAngle(axis, (data.BendMin + data.BendMax) * 0.5f), length);
        var rest = TransformMath.MultiplyRotations(Quaternion.Conjugate(parent.Along), Placement.Unit(data.Rest));
        var (toParent, toPart) = (Quaternion.Conjugate(parent.Along), Quaternion.Conjugate(part.Along));
        var joined = bodies.CreateSwingTwistJoint(new SwingTwistJointDesc(
            parent.Joint,
            part.Joint,
            Placement.Rotate(toParent, Placement.Rotate(Quaternion.Conjugate(parent.Rotation), part.Position - parent.Position) - parent.Center),
            Placement.Rotate(toPart, -part.Center),
            Placement.Rotate(rest, middle),
            Placement.Rotate(toPart, length),
            Placement.Rotate(rest, axis),
            Placement.Rotate(toPart, axis),
            (data.BendMax - data.BendMin) * 0.5f,
            data.Side,
            data.Twist,
            friction));
        if (!joined) throw new InvalidOperationException($"The RagdollPart of {part.Joint} could not be joined to that of {parent.Joint}.");
    }

    /// <summary>Keeps the figure where it is shown, in the space of what it stands under now, so that it stays there when the Game moves the character to it.</summary>
    private static void LetGo(World world, LimpFigure figure, in Ragdoll ragdoll, Query<Mut<Velocity>, Mut<StepPoses>> moving)
    {
        (figure.IsReleased, figure.Settings) = (true, ragdoll);
        foreach (var part in figure.Parts)
        {
            if (!world.TryGet(part.Joint, out Transform local)) continue;
            (part.HeldTranslation, part.HeldRotation) = (local.Translation, local.Rotation);
            if (part.Parent is null && world.TryGet(part.Joint, out ChildOf child))
                (part.HeldTranslation, part.HeldRotation) = Placement.Of(world, child.Parent).Under(part.Position, part.Rotation);
            if (moving.TryGet(part.Joint, out var velocity, out _)) velocity.Value = default;
        }
    }

    public static SystemDefinition ReadSystem { get; } = SystemDefinition.Define(
        ReadSystemId,
        on: CoreSchedules.FixedUpdate,
        @in: [PhysicsPlugin.PhysicsSetId],
        after: [PhysicsStep.WritebackSystemId],
        before: [PhysicsStep.RecordSystemId],
        run: static (LimpFigures figures, PhysicsSyncState sync, Query<Mut<Velocity>, Mut<StepPoses>> moving) =>
        {
            foreach (var figure in figures.All.Values)
            {
                if (figure.IsReleased) continue;
                foreach (var part in figure.Parts)
                {
                    if (!moving.TryGet(part.Joint, out var velocity, out var poses)) continue;
                    var was = poses.Value;
                    var now = was with { PreviousTranslation = was.Translation, PreviousRotation = was.Rotation };
                    if (FindBody(sync.ActiveSnapshots, part.Joint) is { } body)
                    {
                        now.Rotation = TransformMath.MultiplyRotations(body.Rotation, Quaternion.Conjugate(part.Along));
                        now.Translation = body.Position - Placement.Rotate(now.Rotation, part.Center);
                        velocity.Value = new Velocity { Linear = body.LinearVelocity, Angular = body.AngularVelocity };
                    }
                    poses.Value = now;
                }
            }
        });

    /// <summary>The state of a body that moved or went to sleep in this step; they are in the order of their Entities.</summary>
    private static BodyStateSnapshot? FindBody(List<BodyStateSnapshot> states, Entity entity)
    {
        var (low, high) = (0, states.Count - 1);
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var raw = states[middle].Entity.Raw;
            if (raw == entity.Raw) return states[middle];
            if (raw < entity.Raw) low = middle + 1;
            else high = middle - 1;
        }
        return null;
    }

    public static SystemDefinition PoseSystem { get; } = SystemDefinition.Define(
        PoseSystemId,
        on: CoreSchedules.PostUpdate,
        @in: [TransformPlugin.PoseSetId, AnimationPlugin.LimbsSetId],
        after: [AnimationPlugin.TwoBoneIkSystemId, AnimationPlugin.FabrikIkSystemId],
        edit: EditPolicy.Skip,
        run: static (ResMut<LimpFigures> limp, TimeData time, FixedTimeData fixedTime, Hierarchy hierarchy, Query<StepPoses> steps,
            Query<Mut<Transform>, Mut<GlobalTransform>> nodes, Query<GlobalTransform> globals, Query<ChildOf> parents, Query<Mut<RagdollState>> states) =>
        {
            var figures = limp.Value;
            if (figures.All.Count == 0) return;
            var world = (World)hierarchy;
            var pose = new JointPose(nodes.Rows, globals.Rows, parents.Rows, hierarchy);
            var share = fixedTime.Step > 0f ? fixedTime.Accumulator / fixedTime.Step : 0f;
            figures.Work.Clear();
            foreach (var (owner, figure) in figures.All)
            {
                if (figure.IsReleased) Show(world, pose, figure, figure.Weight);
                else
                {
                    foreach (var part in figure.Parts)
                    {
                        if (!steps.TryGet(part.Joint, out var poses)) continue;
                        part.Position = SimMath.Lerp(poses.PreviousTranslation, poses.Translation, share);
                        part.Rotation = Placement.Mix(poses.PreviousRotation, poses.Rotation, share);
                        if (part.Parent is null)
                            (part.HeldTranslation, part.HeldRotation) = parents.TryGet(part.Joint, out var child)
                                ? Placement.Of(world, child.Parent).Under(part.Position, part.Rotation)
                                : (part.Position, part.Rotation);
                        else
                            part.HeldRotation = TransformMath.MultiplyRotations(Quaternion.Conjugate(Above(world, part)), part.Rotation);
                    }
                    Show(world, pose, figure, 1f);
                }

                if (states.TryGet(owner, out var state)) state.Value = new RagdollState { Weight = figure.Weight };
                if (!figure.IsReleased) continue;
                if (figure.Weight <= 0f) figures.Work.Add(owner);
                figure.Weight = figure.Settings.BlendOut > 0f ? MathF.Max(0f, figure.Weight - time.Dt / figure.Settings.BlendOut) : 0f;
            }
            foreach (var owner in figures.Work) figures.All.Remove(owner);
        });

    /// <summary>How the direct parent of a part is turned, which hangs with the Joints between the two parts on the part above.</summary>
    private static Quaternion Above(World world, LimpPart part)
    {
        var turn = Quaternion.Identity;
        for (Entity? at = part.Joint; world.TryGet(at.Value, out ChildOf child); at = child.Parent)
        {
            if (child.Parent == part.Parent!.Joint) break;
            if (world.TryGet(child.Parent, out Transform between)) turn = TransformMath.MultiplyRotations(Placement.Unit(between.Rotation), turn);
        }
        return TransformMath.MultiplyRotations(part.Parent!.Rotation, turn);
    }

    /// <summary>Writes the held pose over that of the animation, by <paramref name="weight"/>. Only the part that the figure hangs on is moved: the others keep the length of their limbs.</summary>
    private static void Show(World world, in JointPose pose, LimpFigure figure, float weight)
    {
        // Slow at both ends, so that the figure does not start or stop with a jerk.
        weight = weight * weight * (3f - 2f * weight);
        foreach (var part in figure.Parts)
        {
            if (!pose.TryGetLocal(part.Joint, out var local)) continue;
            // What stands there is either what an animation wrote in this Step, or still what the Ragdoll wrote in the last.
            if (local != part.Written) part.Own = local;
            part.Written = part.Own with { Rotation = Placement.Mix(part.Own.Rotation, part.HeldRotation, weight) };
            if (part.Parent is null)
            {
                part.Written.Translation = SimMath.Lerp(part.Own.Translation, part.HeldTranslation, weight);
                pose.SetTranslation(part.Joint, part.Written.Translation);
            }
            pose.SetRotation(part.Joint, part.Written.Rotation);
        }
        pose.Place(figure.Parts[0].Joint);
    }
}

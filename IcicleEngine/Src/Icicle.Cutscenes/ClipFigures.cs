using System.Numerics;
using Icicle.Animation;
using Icicle.Core;

namespace Icicle.Cutscenes;

/// <summary>
/// The figures that play Animation Clips in Cutscenes. The pose lies over what the Animation Player of a figure shows and is taken away
/// again; the place that a mark gives it stays.
/// </summary>
internal sealed class ClipFigures
{
    /// <summary>The number in <see cref="AnimationEvent.Layer"/>, after the layers of the graph.</summary>
    private const uint EventLayer = AnimationComponents.MaxOverlayLayers + 1;

    /// <summary>The Animation Player found for an Entity.</summary>
    private readonly Dictionary<Entity, Entity> _players = [];
    private readonly Dictionary<Entity, AnimationOverride> _poses = [];
    private readonly List<Entity> _over = [];

    /// <summary>The one Animation Player at or below <paramref name="who"/>, or none. <paramref name="says"/> tells what is wrong then; it is null while a Scene below has yet to spawn.</summary>
    public Entity PlayerOf(World world, Entity who, out string? says)
    {
        says = null;
        if (_players.TryGetValue(who, out var known) && world.Has<AnimationPlayer>(known)) return known;
        _players.Remove(who);
        var (found, count, waits) = (Entity.None, 0, false);
        Look(who);
        if (count == 1 && !waits) return _players[who] = found;
        if (!waits) says = count == 0 ? "has no Animation Player, nor has anything below it" : $"has {count} Animation Players at or below it";
        return Entity.None;

        void Look(Entity entity)
        {
            if (world.Has<AnimationPlayer>(entity)) (found, count) = (entity, count + 1);
            waits |= world.Has(entity, SceneComponents.SceneInstance) && SceneCodec.GetSceneInstanceState(world, entity)?.State == "loading";
            foreach (var child in world.Children(entity)) Look(child);
        }
    }

    /// <summary>What is wrong with putting <paramref name="who"/> at the place of <paramref name="mark"/>, if anything.</summary>
    public static string? WhyNotAt(World world, Entity who, Entity mark)
    {
        if (!world.Has<Transform>(who)) return "it has no place itself, being without a Transform";
        if (!world.Has<Transform>(mark)) return "its mark has no Transform";
        for (Entity? above = mark; above is { } e; above = ValueCodec.TryGetParent(world, e))
        {
            if (e == who) return "its mark is a part of it and would run before it";
        }
        return null;
    }

    /// <summary>Lays the pose of every clip that is on over its figure, and takes away those that are over. No Animation Player runs in Edit Mode, so what is lent is the pose itself.</summary>
    public void Pose(World world, IReadOnlyList<Shown> shown, ShownValues values)
    {
        _poses.Clear();
        if (shown.Count == 0) _players.Clear();
        foreach (var one in shown)
        {
            if (one.Now.State == CutsceneState.Stopped) continue;
            foreach (var (who, _, block, handle, clip, length) in Blocks(world, one))
            {
                var offset = one.Now.Time - block.At;
                if (offset < 0f || offset >= length) continue;
                var weight = MathF.Min(block.FadeIn > 0f ? offset / block.FadeIn : 1f, block.FadeOut > 0f ? (length - offset) / block.FadeOut : 1f);
                if (weight <= 0f || PlayerOf(world, who, out _) is not { IsNone: false } player) continue;

                // The one that began last covers the one before as far as it has faded in.
                weight = MathF.Min(weight, 1f);
                var pose = _poses.GetValueOrDefault(player);
                (pose.Clip[0], pose.Time[0], pose.Share[0]) = (pose.Clip[1], pose.Time[1], MathF.Min(pose.Share[1], 1f - weight));
                (pose.Clip[1], pose.Time[1], pose.Share[1]) = (handle, SecondOf(block, clip, offset).Time, weight);
                pose.Weight = pose.Share[0] + pose.Share[1];
                _poses[player] = pose;
            }
        }

        _over.Clear();
        foreach (var (player, _) in Query<AnimationOverride>.In(world))
        {
            if (!_poses.ContainsKey(player)) _over.Add(player);
        }
        foreach (var player in _over) world.Remove<AnimationOverride>(player);
        foreach (var (player, pose) in _poses)
        {
            if (values.Lends) AnimationPlugin.PoseStanding(world, player, pose, (entity, component, words) => values.SetWords(world, entity, component, words));
            else world.Set(player, pose);
        }
    }

    /// <summary>Puts figures where their marks say, moved on by the travel of the clip; at the end of a clip for the last time.</summary>
    public void Place(World world, IReadOnlyList<Shown> shown, ShownValues values)
    {
        (Query Places, Query Parents)? rows = null;
        foreach (var one in shown)
        {
            foreach (var (who, mark, block, _, clip, length) in Blocks(world, one))
            {
                if (mark.IsNone || !world.TryGet(who, out Transform own)) continue;
                var (offset, end) = (one.Now.Time - block.At, block.At + length);
                if (offset < 0f || (offset >= length && !(end > one.Since && end <= one.Now.Time))) continue;

                var (time, wraps) = SecondOf(block, clip, MathF.Min(offset, length));
                var travel = clip.Root is { } root ? root.Between(block.From, time, wraps, clip.Duration) : default;
                if (TransformMath.TransformUnder(TransformMath.CurrentGlobalMatrix(world, mark)) is not { HasValue: true } at) continue;
                // The mark only gives a place: the figure keeps its scale, and goes as far as its feet do.
                var (places, parents) = rows ??= (Query<Transform>.In(world).Rows, Query<ChildOf>.In(world).Rows);
                travel = travel.UpTo(who, PlayerOf(world, who, out _), places, parents)
                    .OutOf(new Transform(default, at.Value.Rotation, own.Scale * ScaleAbove(world, who)));
                var place = new Transform(at.Value.Translation + travel.Move, at.Value.Rotation * SimMath.AxisAngle(Vector3.UnitY, travel.Turn));
                var above = ValueCodec.TryGetParent(world, who) is { } parent ? TransformMath.CurrentGlobalMatrix(world, parent) : [];
                if (TransformMath.TransformUnder(TransformMath.GlobalMatrix(place), above) is not { HasValue: true } local) continue;
                var placed = own with { Translation = local.Value.Translation, Rotation = local.Value.Rotation };
                if (placed != own) values.Set(world, who, placed);
                // A body would gather speed for as long as it is held.
                foreach (var id in (ReadOnlySpan<string>)["icicle.Velocity", "icicle.Velocity2D"])
                {
                    if (world.Registry.GetEntry(ComponentDefinition.Kind, id)?.Value is { } velocity && world.Has(who, velocity))
                        values.SetWords(world, who, velocity, new uint[velocity.Schema.StrideWords]);
                }
            }
        }
    }

    /// <summary>
    /// The scale that what is above <paramref name="who"/> gives to something in it that stands along the axes of a mark. A mirror above it
    /// shows as one in X there, which is how <see cref="TransformMath.TransformUnder"/> turns it.
    /// </summary>
    private static Vector3 ScaleAbove(World world, Entity who)
    {
        // shortcut: right where what is above has one size in all directions; take the whole matrix when a figure has to walk under another.
        var scale = Vector3.One;
        for (var next = ValueCodec.TryGetParent(world, who); next is { } above && world.TryGet(above, out Transform at); next = ValueCodec.TryGetParent(world, above)) scale *= at.Scale;
        var size = Vector3.Abs(scale);
        return scale.X * scale.Y * scale.Z < 0f ? size with { X = -size.X } : size;
    }

    /// <summary>Sends the Animation Events that clips passed after <see cref="Shown.Since"/>, but for those before <paramref name="from"/>, which were skipped.</summary>
    public void SendEvents(World world, in Shown shown, float from)
    {
        foreach (var (who, _, block, handle, clip, length) in Blocks(world, shown))
        {
            if (clip.Events.Count == 0 || shown.Now.Time < block.At || PlayerOf(world, who, out _) is not { IsNone: false } player) continue;
            var loops = block.Loop && clip.Duration > 0f;
            for (var round = loops ? Math.Max(0, (int)((from - block.At) * block.Speed / clip.Duration) - 1) : 0; Round(shown, round) && loops; round++) { }

            // Whether the round after this one may have some.
            bool Round(in Shown shown, int round)
            {
                foreach (var e in clip.Events)
                {
                    var offset = (e.Time + round * clip.Duration - block.From) / block.Speed;
                    var at = block.At + offset;
                    if (offset > length || at > shown.Now.Time) return false;
                    if (offset < 0f || at <= shown.Since || at < from) continue;
                    world.Send(new AnimationEvent { Player = player, Clip = handle, Layer = EventLayer, Time = e.Time, Name = e.Name, Payload = e.Payload, Value = e.Value });
                }
                return true;
            }
        }
    }

    /// <summary>The second of the clip after so many of its block, and how often it has started over.</summary>
    private static (float Time, int Wraps) SecondOf(CutsceneClip block, AnimationClip clip, float offset)
    {
        var time = block.From + offset * block.Speed;
        if (!block.Loop || !(clip.Duration > 0f)) return (MathF.Min(time, clip.Duration), 0);
        var wraps = (int)MathF.Floor(time / clip.Duration);
        return (Math.Clamp(time - wraps * clip.Duration, 0f, clip.Duration), wraps);
    }

    /// <summary>The clips of a Cutscene, in the order in which they begin, of figures that are there.</summary>
    private static IEnumerable<(Entity Who, Entity Mark, CutsceneClip Block, AssetHandle Handle, AnimationClip Clip, float Length)> Blocks(World world, Shown shown)
    {
        var (plan, assets) = (shown.Plan, AssetStore.Of(world)!);
        foreach (var i in plan.ClipsInOrder)
        {
            var (who, mark, handle) = plan.Clips[i];
            if (shown.Find(world, who) is not { IsNone: false } entity || assets.GetData<AnimationClip>(handle) is not { } clip) continue;
            var block = plan.Data.Clips[i];
            yield return (entity, shown.Find(world, mark), block, new AssetHandle(handle), clip, plan.Data.LengthOf(block, clip.Duration));
        }
    }
}

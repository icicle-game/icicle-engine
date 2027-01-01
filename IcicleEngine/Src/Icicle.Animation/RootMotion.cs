using System.Numerics;
using Icicle.Core;

namespace Icicle.Animation;

/// <summary>What takes the travel of the clips.</summary>
public enum RootMotionDrive
{
    /// <summary>The Transform of the Entity itself. Nothing stops it, so it goes through walls.</summary>
    Transform,
    /// <summary>The CharacterController of the Entity or the nearest one above it, which walls and slopes stop. The clips then advance in FixedUpdate: what a Game sets in Update counts from the next physics step.</summary>
    Character,
}

/// <summary>Moves and turns something by the travel of the Animation Clips that the <see cref="AnimationPlayer"/> plays. Without it such clips walk on the spot, and clips that have no travel never move anything.</summary>
[IcicleComponent("icicle.RootMotion", Icon = "translate", Requires = [typeof(AnimationPlayer), typeof(RootMotionStep), typeof(Transform)])]
public partial struct RootMotion
{
    /// <summary>What moves: the Entity itself, or the character it is the figure of.</summary>
    public RootMotionDrive Drive;
}

/// <summary>How far the clips of a Player with <see cref="RootMotion"/> went when they last advanced. The engine writes it, and a Game only reads it.</summary>
[IcicleComponent("icicle.RootMotionStep", Derived = true)]
public partial struct RootMotionStep
{
    /// <summary>The way along the axes the Player had before it turned and before its scale.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 Move;
    /// <summary>The turn about the Y axis of the Player, to the left when positive.</summary>
    [IcicleField(Unit = "rad")]
    public float Turn;
    /// <summary>Part of the pose that comes from clips with travel, from 0 to 1. A character adds the rest of the velocity in its CharacterMove: none of it at 1, all at 0.</summary>
    public float Share;
    /// <summary>Whether one of the clips moves up and down as well. A character then goes exactly that high, and gravity rests.</summary>
    public bool Height;

    internal readonly RootTravel Travel => new(Move, Turn);
}

/// <summary>
/// There while Players may advance in FixedUpdate: the Plugin that moves the characters inserts it.
/// <paramref name="isShownLate"/> says that what they move is drawn between its last two physics steps, so their pose has to be as well.
/// </summary>
internal sealed class FixedAnimation(bool isShownLate) : IResource<FixedAnimation>, IGoesBack
{
    public static ResourceDefinition<FixedAnimation> Definition { get; } = ResourceDefinition.DefineObject<FixedAnimation>("icicle.FixedAnimation", state: false, threadSafe: true);

    /// <summary>What the slots of each such Player held before the latest physics step.</summary>
    public Dictionary<Entity, (AnimationPlayer Slots, AnimationLayers Layers)> Before { get; } = [];

    object IGoesBack.Capture() => Before.ToArray();

    void IGoesBack.GoBack(object image)
    {
        Before.Clear();
        foreach (var (entity, before) in (KeyValuePair<Entity, (AnimationPlayer, AnimationLayers)>[])image) Before.Add(entity, before);
    }

    /// <summary>How many seconds before the latest physics step the picture is.</summary>
    public float Late(FixedTimeData time) => isShownLate ? time.Step - time.Accumulator : 0f;
}

/// <summary>Adds up the travel of the slots of an Animation Player, or of one of its layers, by their weight.</summary>
internal struct RootMotionSum
{
    /// <summary>Whether anybody asks for the travel.</summary>
    public bool IsWanted;
    /// <summary>Whether the slots are those of a layer, which counts only where it drives the node the travel comes from.</summary>
    public bool IsLayer;
    /// <summary>The mask of the layer.</summary>
    public AnimationGraphMask? Mask;
    /// <summary>Target Id of the node the travel comes from, once a clip told.</summary>
    public uint? Node;

    private float _weight;
    private RootMotionStep _sum;

    public readonly bool IsEmpty => _weight == 0f;

    /// <summary>The mean by weight.</summary>
    public readonly RootMotionStep Mean => IsEmpty ? default : _sum with { Move = _sum.Move / _weight, Turn = _sum.Turn / _weight, Share = _sum.Share / _weight };

    /// <summary>Adds a slot that played <paramref name="clip"/> for <paramref name="seconds"/> of the clip, which took it from one time to another.</summary>
    public void Add(AnimationClip clip, float weight, float from, float to, double seconds, bool loops)
    {
        if (IsLayer && !Drives(clip)) return;
        _weight += weight;
        if (clip.Root is not { } root) return;
        Node = root.Target;
        var wraps = 0L;
        if (loops && clip.Duration > 0f)
        {
            // A Game may set any time.
            var start = from - Math.Floor((double)from / clip.Duration) * clip.Duration;
            wraps = (long)Math.Round((start + seconds - to) / clip.Duration);
            from = (float)start;
        }
        var travel = root.Between(from, to, wraps, clip.Duration);
        _sum.Move += travel.Move * weight;
        _sum.Turn += travel.Turn * weight;
        _sum.Share += weight;
        _sum.Height |= root.Height && (from != to || wraps != 0);
    }

    private readonly bool Drives(AnimationClip clip) => clip.Root is { } root
        ? Mask is not { } mask || mask.Matches(root.Target, clip.TargetPaths?.GetValueOrDefault(root.Target))
        : Node is { } node && clip.GetResolvedChannels(CoreComponents.Transform, Mask).ContainsKey(node);

    /// <summary>What is left of <paramref name="below"/> under a layer that applies with <paramref name="weight"/>.</summary>
    public readonly RootMotionStep Over(in RootMotionStep below, float weight)
    {
        if (IsEmpty) return below;
        var (rest, own) = (1f - weight, Mean);
        return new RootMotionStep
        {
            Move = below.Move * rest + own.Move * weight,
            Turn = below.Turn * rest + own.Turn * weight,
            Share = below.Share * rest + own.Share * weight,
            Height = (below.Height && rest > 0f) || own.Height,
        };
    }
}

/// <summary>How far something went and turned about +Y, in the space it started from.</summary>
internal readonly record struct RootTravel(Vector3 Move, float Turn)
{
    /// <summary>This travel and then <paramref name="next"/>, which starts where this one ends.</summary>
    public RootTravel Then(RootTravel next) => new(Move + Turned(next.Move, Turn), Turn + next.Turn);

    /// <summary>The way back.</summary>
    public RootTravel Back() => new(Turned(-Move, -Turn), -Turn);

    /// <summary>This travel <paramref name="count"/> times in a row, the way back when that is negative.</summary>
    public RootTravel Times(long count)
    {
        var (total, step) = (default(RootTravel), count < 0 ? Back() : this);
        for (var left = Math.Abs(count); left > 0; left >>= 1)
        {
            if ((left & 1) != 0) total = total.Then(step);
            step = step.Then(step);
        }
        return total;
    }

    /// <summary>This travel, made in the space of something that stands at <paramref name="place"/>, as it is outside of it.</summary>
    public RootTravel OutOf(in Transform place) => new(
        Vector3.Transform(Move * place.Scale, place.Rotation),
        // In a mirror a turn to the left is one to the right.
        place.Scale.X * place.Scale.Z < 0f ? -Turn : Turn);

    /// <summary>
    /// This travel of the Animation Player <paramref name="player"/> in the space of <paramref name="top"/>, which is the Player or an
    /// Entity above it: as the Player and what is in between stand.
    /// </summary>
    /// <param name="places">Reads Transform.</param>
    /// <param name="parents">Reads ChildOf.</param>
    public RootTravel UpTo(Entity top, Entity player, Query places, Query parents)
    {
        var (travel, at) = (this, new RowLocation());
        for (Entity? next = player; next is { } entity && entity != top; next = JointPose.ParentOf(parents, entity))
        {
            if (places.Locate(entity, ref at) && at.Chunk!.TryGetColumn(CoreComponents.Transform, out var place)) travel = travel.OutOf(place.Get<Transform>(at.Row));
        }
        return travel;
    }

    private static Vector3 Turned(Vector3 v, float angle)
    {
        if (angle == 0f) return v;
        var (sin, cos) = SimMath.SinCos(angle);
        return new Vector3(v.X * cos + v.Z * sin, v.Y, v.Z * cos - v.X * sin);
    }
}

/// <summary>The travel taken out of an <see cref="AnimationClip"/>, whose pose walks on the spot: where the Animation Player is and how far it has turned at each key.</summary>
/// <param name="Target">Target Id of the node the travel comes from, which tells whether the mask of a layer covers it.</param>
/// <param name="Times">Key times in seconds.</param>
/// <param name="Move">Three numbers for each key: meters in the space of the Animation Player.</param>
/// <param name="Turn">One number for each key: radians about +Y, which go on past a full turn.</param>
/// <param name="Height">Whether the height in <paramref name="Move"/> is travel too. Otherwise it is 0, and the pose holds it.</param>
public sealed record AnimationRootTrack(uint Target, float[] Times, float[] Move, float[] Turn, bool Height = false)
{
    private RootTravel Key(int index) => new(new Vector3(Move.AsSpan(index * 3, 3)), Turn[index]);

    internal RootTravel At(float time)
    {
        var next = Array.BinarySearch(Times, time);
        if (next >= 0) return Key(next);
        next = ~next;
        if (next == 0) return Key(0);
        if (next == Times.Length) return Key(next - 1);
        var (a, b) = (Key(next - 1), Key(next));
        var part = (time - Times[next - 1]) / (Times[next] - Times[next - 1]);
        return new RootTravel(SimMath.Lerp(a.Move, b.Move, part), a.Turn + (b.Turn - a.Turn) * part);
    }

    /// <summary>
    /// The travel from one time of a clip to another. A clip of <paramref name="duration"/> seconds that started over in between
    /// did so <paramref name="wraps"/> times, counted down when it plays backwards.
    /// </summary>
    internal RootTravel Between(float from, float to, long wraps = 0, float duration = 0f)
    {
        var (back, on) = (At(from).Back(), At(to));
        if (wraps == 0) return back.Then(on);
        var start = At(0f);
        var cycle = start.Back().Then(At(duration));
        return back.Then(start).Then(cycle.Times(wraps)).Then(start.Back()).Then(on);
    }

    /// <summary>Fails for a track that cannot be played.</summary>
    internal AnimationRootTrack Checked(string path)
    {
        if (Times.Length == 0 || Move.Length != Times.Length * 3 || Turn.Length != Times.Length)
            throw new FormatException($"\"{path}\" root must hold times, 3 numbers in move and one number in turn for each of them.");
        for (var i = 0; i < Times.Length; i++)
        {
            if (!float.IsFinite(Times[i]) || (i > 0 && Times[i] <= Times[i - 1]))
                throw new FormatException($"\"{path}\" root must have finite, strictly increasing times.");
            var (move, turn) = Key(i);
            if (!float.IsFinite(move.X + move.Y + move.Z + turn))
                throw new FormatException($"\"{path}\" root must have finite numbers in move and turn.");
            if (!Height && move.Y != 0f)
                throw new FormatException($"\"{path}\" root moves up or down, which needs height = true.");
        }
        return this;
    }
}

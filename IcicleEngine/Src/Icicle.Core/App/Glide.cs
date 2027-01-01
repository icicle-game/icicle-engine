using System.Numerics;
using System.Runtime.InteropServices;

namespace Icicle.Core;

/// <summary>
/// After a game went back, what the other players move is elsewhere than the last picture showed it. This has it glide there in the next
/// pictures: the difference is laid over the World, less of it each time, and taken off before anything but the picture reads it. What
/// was guessed rightly, such as all that the player here does, is drawn where it is.
/// </summary>
internal sealed class Glide(World world)
{
    /// <summary>The seconds after which half of the difference is left.</summary>
    private const float HalfLife = 0.05f;
    /// <summary>In meters. What is further away was put there, and did not move.</summary>
    private const float Far = 4f;
    private const float Least = 0.0005f;

    /// <summary>The words of a Transform, for an Entity with a parent, or of a GlobalTransform.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Words(Vector4 A, Vector4 B, Vector4 C);

    /// <summary>How a picture showed an Entity.</summary>
    private readonly record struct Shown(Entity Entity, Entity Parent, Words Words);

    /// <summary>By how much it was elsewhere, relative to its parent.</summary>
    private readonly record struct Off(Vector3 At, Quaternion Turn, Entity Parent);

    private readonly Query _nodes = world.Query(new QuerySpec([QueryTerm.Read(CoreComponents.Transform), QueryTerm.Read(CoreComponents.GlobalTransform)]));
    // By the index of the Entity.
    private Shown[] _shown = [];
    private readonly Dictionary<Entity, Off> _off = [];
    // The same for where Cameras look from that show a shot.
    private readonly Dictionary<Entity, CameraShown> _eyes = [];
    private readonly Dictionary<Entity, Off> _eyesOff = [];
    private readonly List<(Entity Camera, CameraShown Shown)> _ownEyes = [];
    // How much of the differences is still laid over.
    private float _left;
    // The next picture is told of what was laid elsewhere in the last one, also when it belongs where it is then.
    private readonly List<Entity> _laid = [];
    // What was in the World before, in the order in which it was changed.
    private readonly List<(Entity Entity, bool IsLocal, Words Words)> _own = [];
    private readonly List<(Chunk Chunk, uint Tick)> _ticks = [];

    /// <summary>Keeps how the last picture showed everything.</summary>
    public void Note()
    {
        if (_shown.Length < world.NextEntityIndex) _shown = new Shown[world.NextEntityIndex * 2];
        else Array.Clear(_shown);
        for (var walk = _nodes.Walk(); walk.MoveNext();)
        {
            var locals = Column(walk.Chunk, isLocal: true);
            var globals = Column(walk.Chunk, isLocal: false);
            for (var row = walk.From; row < walk.To; row++)
            {
                var (entity, parent) = (walk.Chunk.AllEntities[row], ParentIn(walk.Chunk, row));
                var words = parent.IsNone ? globals[row] : locals[row];
                _shown[entity.Index] = new(entity, parent, _off.Count > 0 && _off.TryGetValue(entity, out var off) ? Moved(words, off) : words);
            }
        }
        _eyes.Clear();
        foreach (var (camera, eye) in Query<CameraShown>.In(world))
        {
            if (eye.IsElsewhere) _eyes.Add(camera, _eyesOff.TryGetValue(camera, out var off) ? Moved(eye, off) : eye);
        }
    }

    /// <summary>Finds what is elsewhere now, in the same Step.</summary>
    public void Compare()
    {
        _off.Clear();
        _eyesOff.Clear();
        _left = 1;
        for (var walk = _nodes.Walk(); walk.MoveNext();)
        {
            var locals = Column(walk.Chunk, isLocal: true);
            var globals = Column(walk.Chunk, isLocal: false);
            for (var row = walk.From; row < walk.To; row++)
            {
                var (entity, parent) = (walk.Chunk.AllEntities[row], ParentIn(walk.Chunk, row));
                if (entity.Index >= _shown.Length || _shown[entity.Index] is var before && (before.Entity != entity || before.Parent != parent)) continue;
                var words = parent.IsNone ? globals[row] : locals[row];
                if (before.Words == words) continue;
                Add(_off, entity, parent, PoseOf(before.Words, parent.IsNone), PoseOf(words, parent.IsNone));
            }
        }
        foreach (var (camera, eye) in Query<CameraShown>.In(world))
        {
            // What was cut to is there at once.
            if (eye.IsElsewhere && _eyes.TryGetValue(camera, out var before) && before.Cut == eye.Cut) Add(_eyesOff, camera, Entity.None, new(before.Place, before.Turn), new(eye.Place, eye.Turn));
        }
    }

    private static void Add(Dictionary<Entity, Off> to, Entity entity, Entity parent, in Transform before, in Transform now)
    {
        var off = new Off(before.Translation - now.Translation, Quaternion.Normalize(before.Rotation * Quaternion.Conjugate(now.Rotation)), parent);
        var far = off.At.Length();
        if (far < Far && (far > Least || new Vector3(off.Turn.X, off.Turn.Y, off.Turn.Z).Length() > Least)) to.Add(entity, off);
    }

    /// <summary>Lays what is left of the difference over the World.</summary>
    public void Lay(float dt)
    {
        if (_off.Count == 0 && _eyesOff.Count == 0 && _laid.Count == 0) return;
        foreach (var entity in _laid) if (Find(entity, out var chunk, out _)) Mark(chunk);
        _laid.Clear();
        _left *= SimMath.Pow(0.5f, dt / HalfLife);
        if (_left < 0.01f)
        {
            _off.Clear();
            _eyesOff.Clear();
        }
        foreach (var (camera, off) in _eyesOff)
        {
            if (!world.TryGet(camera, out CameraShown eye) || !eye.IsElsewhere) continue;
            _ownEyes.Add((camera, eye));
            Put(camera, Moved(eye, off));
        }
        foreach (var (entity, off) in _off)
        {
            if (off.Parent.IsNone || !Find(entity, out var chunk, out var row)) continue;
            ref var words = ref Column(chunk, isLocal: true)[row];
            _own.Add((entity, true, words));
            words = Moved(words, off);
        }
        foreach (var (entity, off) in _off)
        {
            if (!Find(entity, out var chunk, out var row) || IsBelowAnother(off.Parent)) continue;
            Keep(entity);
            if (off.Parent.IsNone)
            {
                ref var words = ref Column(chunk, isLocal: false)[row];
                words = Moved(words, off);
                for (var link = world.FirstChildLink(entity.Index); link != 0; link = world.NextSiblingLink(link - 1))
                {
                    if (world.TryGetLocationByIndex(link - 1, out var generation, out _, out _, out _)) Place(Entity.FromParts(link - 1, generation), words);
                }
            }
            else if (Find(off.Parent, out var above, out var at)) Place(entity, Column(above, isLocal: false)[at]);
        }
        world.BumpStamp(CoreComponents.GlobalTransform);
    }

    /// <summary>Takes it off again: the World is as if it had never been there.</summary>
    public void TakeOff()
    {
        for (var i = _own.Count - 1; i >= 0; i--)
        {
            var (entity, isLocal, words) = _own[i];
            if (Find(entity, out var chunk, out var row)) Column(chunk, isLocal)[row] = words;
        }
        foreach (var (camera, eye) in _ownEyes) Put(camera, eye);
        for (var i = _ticks.Count - 1; i >= 0; i--) _ticks[i].Chunk.Ticks[_ticks[i].Chunk.Archetype.GlobalTransformSlot] = _ticks[i].Tick;
        _own.Clear();
        _ownEyes.Clear();
        _ticks.Clear();
    }

    // It is no change that anything else is to hear of.
    private void Put(Entity camera, in CameraShown eye)
    {
        if (world.Has<CameraShown>(camera)) CameraShown.WriteRow(world.GetRawWords(camera, CameraShown.Definition), 0, in eye);
    }

    private void Place(Entity entity, in Words parent) =>
        TransformMath.PlaceSubtree(entity, _nodes, world, MemoryMarshal.Cast<Words, float>(new ReadOnlySpan<Words>(in parent)));

    /// <summary>Keeps the places in the world of an Entity and of all below it, which are to change.</summary>
    private void Keep(Entity entity)
    {
        if (!Find(entity, out var chunk, out var row)) return;
        _own.Add((entity, false, Column(chunk, isLocal: false)[row]));
        _laid.Add(entity);
        Mark(chunk);
        for (var link = world.FirstChildLink(entity.Index); link != 0; link = world.NextSiblingLink(link - 1))
        {
            if (world.TryGetLocationByIndex(link - 1, out var generation, out _, out _, out _)) Keep(Entity.FromParts(link - 1, generation));
        }
    }

    private void Mark(Chunk chunk)
    {
        ref var tick = ref chunk.Ticks[chunk.Archetype.GlobalTransformSlot];
        if (tick == world.Tick) return;
        _ticks.Add((chunk, tick));
        tick = world.Tick;
    }

    private bool IsBelowAnother(Entity parent)
    {
        for (; !parent.IsNone && Find(parent, out var chunk, out var row); parent = ParentIn(chunk, row)) if (_off.ContainsKey(parent)) return true;
        return false;
    }

    private bool Find(Entity entity, out Chunk chunk, out int row) =>
        world.TryLocate(entity, out var archetype, out chunk, out row) && archetype is { TransformSlot: >= 0, GlobalTransformSlot: >= 0 };

    /// <summary>What an Entity moves along with, or none.</summary>
    private Entity ParentIn(Chunk chunk, int row)
    {
        if (chunk.Archetype.ChildOfSlot < 0) return Entity.None;
        var parent = MemoryMarshal.Cast<uint, Entity>(chunk.GetColumn(chunk.Archetype.ChildOfSlot).Words)[row];
        return Find(parent, out _, out _) ? parent : Entity.None;
    }

    private static Span<Words> Column(Chunk chunk, bool isLocal) =>
        MemoryMarshal.Cast<uint, Words>(chunk.GetColumn(isLocal ? chunk.Archetype.TransformSlot : chunk.Archetype.GlobalTransformSlot).Words);

    private static Transform PoseOf(in Words words, bool isGlobal) => isGlobal
        ? TransformMath.TransformUnder(MemoryMarshal.Cast<Words, float>(new ReadOnlySpan<Words>(in words))) is { HasValue: true, Value: var pose } ? pose : new Transform(new Vector3(words.A.W, words.B.W, words.C.W))
        : Transform.ReadRow(MemoryMarshal.Cast<Words, uint>(new ReadOnlySpan<Words>(in words)), 0);

    private Quaternion TurnLeft(in Off off) => SimMath.Slerp(Quaternion.Identity, off.Turn, _left);

    private CameraShown Moved(in CameraShown eye, in Off off) => eye with { Place = eye.Place + off.At * _left, Turn = TurnLeft(off) * eye.Turn };

    private Words Moved(in Words words, in Off off)
    {
        var turn = TurnLeft(off);
        if (!off.Parent.IsNone)
        {
            var local = PoseOf(words, isGlobal: false);
            var row = new Words();
            Transform.WriteRow(MemoryMarshal.Cast<Words, uint>(new Span<Words>(ref row)), 0, local with { Translation = local.Translation + off.At * _left, Rotation = turn * local.Rotation });
            return row;
        }
        // The columns are the axes, which turn.
        var (x, y, z) = (Vector3.Transform(new(words.A.X, words.B.X, words.C.X), turn), Vector3.Transform(new(words.A.Y, words.B.Y, words.C.Y), turn), Vector3.Transform(new(words.A.Z, words.B.Z, words.C.Z), turn));
        var at = new Vector3(words.A.W, words.B.W, words.C.W) + off.At * _left;
        return new(new(x.X, y.X, z.X, at.X), new(x.Y, y.Y, z.Y, at.Y), new(x.Z, y.Z, z.Z, at.Z));
    }
}

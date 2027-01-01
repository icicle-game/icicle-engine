using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Radians, world units, and the seconds to halve the remaining distance.</summary>
public readonly record struct CameraOrbit(float Distance, float Yaw = 0, float Pitch = 0, Vector3 Pivot = default,
    float Radius = .2f, float Clearance = .05f, float HalfLife = .12f, uint Layers = PhysicsConstants.AllLayers);

/// <summary>
/// Whom a <see cref="FollowCamera"/> follows and how far on its way it is, on the Entity of its Camera. The FollowCamera adds,
/// writes and removes it, so that a World put back to an earlier Step has the Camera as it was then.
/// </summary>
[IcicleComponent("icicle.FollowCameraState", Icon = "camera")]
public partial struct FollowCameraState
{
    /// <summary>Which FollowCamera moves this Camera: a number made from the id of its System.</summary>
    public uint Mover;
    /// <summary>The Entity it follows.</summary>
    public Entity Target = Entity.None;
    /// <summary>How far from the target the game wants it.</summary>
    [IcicleField(Unit = "m")]
    public float Distance;
    /// <summary>How far to the left the game has it turned.</summary>
    [IcicleField(Unit = "rad")]
    public float Yaw;
    /// <summary>How far above the target the game wants it, as an angle.</summary>
    [IcicleField(Unit = "rad")]
    public float Pitch;
    /// <summary>The point it looks at, from the origin of the target.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 Pivot;
    /// <summary>The room it needs around itself.</summary>
    [IcicleField(Unit = "m")]
    public float Radius;
    /// <summary>How much further than that it stays away from what is in the way.</summary>
    [IcicleField(Unit = "m")]
    public float Clearance;
    /// <summary>The time in which it halves the way that is left.</summary>
    [IcicleField(Unit = "s")]
    public float HalfLife;
    /// <summary>The physics layers that are in its way.</summary>
    public uint Layers;
    /// <summary>The point it looks at now, which glides after the target.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 CurrentPivot;
    /// <summary>Which way it is turned now, before it makes room for what is in the way.</summary>
    public Quaternion CurrentRotation = Quaternion.Identity;
    /// <summary>How far from that point it is now.</summary>
    [IcicleField(Unit = "m")]
    public float CurrentDistance;
    /// <summary>Whether it jumps to its place in the next Step instead of gliding there.</summary>
    public bool Jumps = true;
    /// <summary>Whether something was in its way in the last Step.</summary>
    public bool Obstructed;
    /// <summary>Whether there was a target in the last Step.</summary>
    public bool HasTarget;
    /// <summary>Where it was put last.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 Translation;
    /// <summary>How it was turned last.</summary>
    public Quaternion Rotation = Quaternion.Identity;

    internal CameraOrbit Orbit
    {
        readonly get => new(Distance, Yaw, Pitch, Pivot, Radius, Clearance, HalfLife, Layers);
        set => (Distance, Yaw, Pitch, Pivot, Radius, Clearance, HalfLife, Layers) = value;
    }
}

/// <summary>
/// A Camera that follows an Entity from a distance and comes closer when something is in the way; each Camera needs one of its
/// own.
/// </summary>
public sealed class FollowCamera
{
    // What the game asked for since the last Step.
    private (Entity Camera, Entity Target, CameraOrbit Orbit)? _asked;
    private bool _teleport;
    private Entity _camera = Entity.None;
    // A copy of what the World holds, once the System runs in one.
    private FollowCameraState _state = new();
    private World? _world;
    private Query<FollowCameraState> _states;
    private uint _mover;
    private readonly Entity[] _exclude = new Entity[2];

    public bool Obstructed => Find().Obstructed;
    public bool HasTarget => Find().HasTarget;
    public Transform Pose => PoseOf(Find());

    private static Transform PoseOf(in FollowCameraState state) => new(state.Translation, state.Rotation, Vector3.One);

    private ref FollowCameraState Find()
    {
        if (_world is null) return ref _state;
        (_camera, _state) = (Entity.None, new());
        foreach (var (entity, state) in _states)
        {
            if (state.Mover == _mover) (_camera, _state) = (entity, state);
        }
        return ref _state;
    }

    /// <summary>
    /// Sets whom the Camera follows, and from where: call it again in every Step in which the player turns the view. Another
    /// Camera jumps to its place, the same one glides there.
    /// </summary>
    public void Follow(Entity camera, Entity target, CameraOrbit orbit)
    {
        if (camera.IsNone || target.IsNone || camera == target) throw new ArgumentException("Expected distinct camera and target entities.");
        Validate(orbit);
        _asked = (camera, target, orbit);
    }

    /// <summary>Jumps to its place in the next Step, for a target that was put somewhere else.</summary>
    public void Teleport() => _teleport = true;

    private void TakeWhatWasAsked()
    {
        if (_asked is var (camera, target, orbit))
        {
            if (camera != _camera)
            {
                if (_world?.Alive(_camera) == true) _world.Remove<FollowCameraState>(_camera);
                _camera = camera;
                _state.Jumps = true;
            }
            (_state.Mover, _state.Target, _state.Orbit) = (_mover, target, orbit);
            _asked = null;
        }
        _state.Jumps |= _teleport;
        _teleport = false;
    }

    /// <summary>
    /// The System that moves the Camera after physics has moved the target, for the game to register under <paramref name="id"/>;
    /// it throws when the Camera has a parent.
    /// </summary>
    public SystemDefinition System(string id) => SystemDefinition.Define(
        id, on: CoreSchedules.PostUpdate, @in: [TransformPlugin.TransformSetId],
        after: [PhysicsStep.InterpolateSystemId], edit: EditPolicy.Skip, pinned: true,
        paramsMap: new() { ["world"] = SystemParam.World() },
        run: ctx =>
        {
            var w = ctx.World;
            if (_world != w) (_world, _states, _mover) = (w, Query<FollowCameraState>.In(w), Fnv1a.Hash32Value(id));
            Find();
            TakeWhatWasAsked();
            if (!w.Alive(_camera)) return;
            if (!w.TryGet(_state.Target, out GlobalTransform target) || !w.Has<Transform>(_camera))
            {
                (_state.HasTarget, _state.Obstructed, _state.Jumps) = (false, false, true);
                w.Set(_camera, _state);
                return;
            }
            if (w.Get(_camera, CoreComponents.ChildOf) is not null)
                throw new InvalidOperationException("A follow camera must be a root Entity.");
            _state.HasTarget = true;
            var dt = w.GetResource(CoreResources.Time).Dt;
            if (dt > 0)
            {
                if (_state.Jumps) CameraShown.Jumped(w, _camera);
                w.Set(_camera, Update(target.Translation, _state.Orbit, dt, w.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)));
                var nodes = w.Query(new QuerySpec([QueryTerm.Read(CoreComponents.Transform), QueryTerm.Write(CoreComponents.GlobalTransform)]));
                TransformMath.PlaceSubtree(_camera, nodes, w);
            }
            w.Set(_camera, _state);
        });

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static void Validate(CameraOrbit orbit)
    {
        if (!(orbit.Distance > 0 && float.IsFinite(orbit.Distance) && float.IsFinite(orbit.Pitch) && float.IsFinite(orbit.Yaw)
            && orbit.HalfLife >= 0 && float.IsFinite(orbit.HalfLife) && orbit.Clearance >= 0 && float.IsFinite(orbit.Clearance)
            && orbit.Radius > 0 && float.IsFinite(orbit.Radius) && Finite(orbit.Pivot)))
            throw new ArgumentOutOfRangeException(nameof(orbit));
    }

    /// <summary>Moves towards the requested pose and then constrains the full path from the actual pivot.</summary>
    public Transform Update(Vector3 target, CameraOrbit orbit, double delta, PhysicsQueries? queries = null)
    {
        Validate(orbit);
        if (!double.IsFinite(delta) || delta < 0) throw new ArgumentOutOfRangeException(nameof(delta));
        var pivot = target + orbit.Pivot;
        if (!Finite(pivot)) throw new ArgumentOutOfRangeException(nameof(target));
        TakeWhatWasAsked();
        if (delta == 0) return PoseOf(_state);
        float pitch = Math.Clamp(orbit.Pitch, -1.56f, 1.56f);
        var rotation = SimMath.YawPitchRoll(orbit.Yaw, -pitch, 0);
        float alpha = _state.Jumps || orbit.HalfLife == 0 ? 1 : (float)(1 - SimMath.Pow(.5, delta / orbit.HalfLife));
        _state.CurrentPivot = SimMath.Lerp(_state.CurrentPivot, pivot, alpha);
        _state.CurrentRotation = Quaternion.Normalize(SimMath.Slerp(_state.CurrentRotation, rotation, alpha));
        _state.CurrentDistance += (orbit.Distance - _state.CurrentDistance) * alpha;
        var offset = _state.CurrentPivot - pivot + Vector3.Transform(Vector3.UnitZ, _state.CurrentRotation) * _state.CurrentDistance;
        float distance = offset.Length();
        _state.Obstructed = false;
        if (distance > 1e-6f)
        {
            var axis = offset / distance;
            (_exclude[0], _exclude[1]) = (_camera, _state.Target);
            var filter = new PhysicsQueryFilter(orbit.Layers, _state.Target.IsNone ? null : _exclude, IncludeSensors: false);
            if (queries?.ShapeCast(QueryShape.Sphere(orbit.Radius), QueryPose.At(pivot), axis, distance, filter) is { } hit)
            {
                offset = axis * Math.Clamp(hit.Distance - orbit.Clearance, 0, distance);
                _state.CurrentDistance = Math.Min(_state.CurrentDistance, offset.Length());
                _state.CurrentPivot = pivot;
                _state.Obstructed = true;
            }
            rotation = SimMath.YawPitchRoll(SimMath.Atan2(axis.X, axis.Z),
                -SimMath.Asin(Math.Clamp(axis.Y, -1, 1)), 0);
        }
        (_state.Jumps, _state.Translation, _state.Rotation) = (false, pivot + offset, rotation);
        return PoseOf(_state);
    }
}

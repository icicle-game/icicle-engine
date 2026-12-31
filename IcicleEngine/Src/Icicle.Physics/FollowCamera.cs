using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Radians, world units, and the seconds to halve the remaining distance.</summary>
public readonly record struct CameraOrbit(float Distance, float Yaw = 0, float Pitch = 0, Vector3 Pivot = default,
    float Radius = .2f, float Clearance = .05f, float HalfLife = .12f, uint Layers = PhysicsConstants.AllLayers);

/// <summary>
/// A Camera that follows an Entity from a distance and comes closer when something is in the way; each Camera needs one of its
/// own.
/// </summary>
public sealed class FollowCamera
{
    private Entity _camera;
    private Entity _target;
    private readonly Entity[] _exclude = new Entity[2];
    private CameraOrbit _orbit;
    private Vector3 _pivot;
    private Quaternion _orientation = Quaternion.Identity;
    private float _distance;
    private bool _snap = true;
    public bool Obstructed { get; private set; }
    public bool HasTarget { get; private set; }
    public Transform Pose { get; private set; } = new Transform();

    /// <summary>
    /// Sets whom the Camera follows, and from where: call it again in every Step in which the player turns the view. Another
    /// Camera jumps to its place, the same one glides there.
    /// </summary>
    public void Follow(Entity camera, Entity target, CameraOrbit orbit)
    {
        if (camera.IsNone || target.IsNone || camera == target) throw new ArgumentException("Expected distinct camera and target entities.");
        Validate(orbit);
        if (camera != _camera) _snap = true;
        (_camera, _target, _orbit) = (camera, target, orbit);
        _exclude[0] = camera;
        _exclude[1] = target;
    }

    /// <summary>Jumps to its place in the next Step, for a target that was put somewhere else.</summary>
    public void Teleport() => _snap = true;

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
            if (_target.IsNone || !w.Alive(_target) || !w.Alive(_camera) ||
                w.Get(_target, CoreComponents.GlobalTransform)?["matrix"] is not float[] matrix ||
                !w.TryGet(_camera, CoreComponents.Transform, out _))
            {
                HasTarget = false;
                Obstructed = false;
                _snap = true;
                return;
            }
            if (w.Get(_camera, CoreComponents.ChildOf) is not null)
                throw new InvalidOperationException("A follow camera must be a root Entity.");
            HasTarget = true;
            var dt = w.GetResource(CoreResources.Time).Dt;
            if (dt <= 0) return;
            if (_snap) CameraShown.Jumped(w, _camera);
            Update(new(matrix[3], matrix[7], matrix[11]), _orbit, dt, w.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries));
            w.Set(_camera, CoreComponents.Transform, Pose);
            var nodes = w.Query(new QuerySpec([QueryTerm.Read(CoreComponents.Transform), QueryTerm.Write(CoreComponents.GlobalTransform)]));
            TransformMath.PlaceSubtree(_camera, nodes, w);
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
        if (delta == 0) return Pose;
        float pitch = Math.Clamp(orbit.Pitch, -1.56f, 1.56f);
        var rotation = Quaternion.CreateFromYawPitchRoll(orbit.Yaw, -pitch, 0);
        float alpha = _snap || orbit.HalfLife == 0 ? 1 : (float)(1 - Math.Pow(.5, delta / orbit.HalfLife));
        _pivot = Vector3.Lerp(_pivot, pivot, alpha);
        _orientation = Quaternion.Normalize(Quaternion.Slerp(_orientation, rotation, alpha));
        _distance += (orbit.Distance - _distance) * alpha;
        var offset = _pivot - pivot + Vector3.Transform(Vector3.UnitZ, _orientation) * _distance;
        float distance = offset.Length();
        Obstructed = false;
        if (distance > 1e-6f)
        {
            var axis = offset / distance;
            var filter = new PhysicsQueryFilter(orbit.Layers, _target.IsNone ? null : _exclude, IncludeSensors: false);
            if (queries?.ShapeCast(QueryShape.Sphere(orbit.Radius), QueryPose.At(pivot), axis, distance, filter) is { } hit)
            {
                offset = axis * Math.Clamp(hit.Distance - orbit.Clearance, 0, distance);
                _distance = Math.Min(_distance, offset.Length());
                _pivot = pivot;
                Obstructed = true;
            }
            rotation = Quaternion.CreateFromYawPitchRoll(MathF.Atan2(axis.X, axis.Z),
                -MathF.Asin(Math.Clamp(axis.Y, -1, 1)), 0);
        }
        _snap = false;
        Pose = new(pivot + offset, new(rotation.X, rotation.Y, rotation.Z, rotation.W), Vector3.One);
        return Pose;
    }
}

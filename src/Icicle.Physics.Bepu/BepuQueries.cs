using System.Numerics;
using System.Runtime.CompilerServices;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.Trees;
using Icicle.Core;

namespace Icicle.Physics.Bepu;

internal static class BepuQueries
{
    private const float MinDim = PhysicsConstants.MinShapeDimension;
    private const float PointProbeRadius = 1e-5f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Matches(BepuSharedState shared, CollidableReference collidable, bool planar, in PhysicsQueryFilter filter, out Entity entity)
    {
        ref readonly var meta = ref shared.TryGetMeta(collidable);
        if (Unsafe.IsNullRef(in meta) ||
            meta.IsPlanar != planar ||
            !meta.Layers.MatchesMask(filter.Mask) ||
            filter.IsExcluded(meta.Entity))
        {
            entity = default;
            return false;
        }
        entity = meta.Entity;
        return true;
    }

    private static int CompareFloatTotal(float left, float right)
    {
        var a = BitConverter.SingleToInt32Bits(left);
        var b = BitConverter.SingleToInt32Bits(right);
        a ^= (a >> 31) & int.MaxValue;
        b ^= (b >> 31) & int.MaxValue;
        return a.CompareTo(b);
    }

    private static int CompareHits(QueryHit a, QueryHit b)
    {
        var cmp = CompareFloatTotal(a.Distance, b.Distance);
        return cmp != 0 ? cmp : a.Entity.Raw.CompareTo(b.Entity.Raw);
    }

    private struct RayCollectHandler(
        BepuSharedState shared,
        bool planar,
        PhysicsQueryFilter filter,
        Vector3 origin,
        Vector3 unitDir,
        bool nearestOnly,
        List<QueryHit>? hits) : IRayHitHandler
    {
        private readonly BepuSharedState _shared = shared;
        private readonly bool _planar = planar;
        private readonly PhysicsQueryFilter _filter = filter;
        private readonly Vector3 _origin = origin;
        private readonly Vector3 _unitDir = unitDir;
        private readonly bool _nearestOnly = nearestOnly;
        private readonly List<QueryHit>? _hits = hits;

        public bool HasHit;
        public QueryHit Best;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool AllowTest(CollidableReference collidable) =>
            Matches(_shared, collidable, _planar, in _filter, out _);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool AllowTest(CollidableReference collidable, int childIndex) => true;

        public void OnRayHit(in RayData ray, ref float maximumT, float t, Vector3 normal, CollidableReference collidable, int childIndex)
        {
            if (!Matches(_shared, collidable, _planar, in _filter, out var entity)) return;
            var nLen = normal.Length();
            var unitN = nLen > 1e-6f ? normal / nLen : -_unitDir;
            var hit = new QueryHit(entity, t, _origin + _unitDir * t, unitN);

            if (_nearestOnly)
            {
                if (!HasHit || CompareHits(hit, Best) < 0)
                {
                    HasHit = true;
                    Best = hit;
                    // Allow equal-t hits through so ascending Entity.Raw tie-breaking sees every candidate.
                    maximumT = t;
                }
            }
            else
            {
                _hits!.Add(hit);
            }
        }
    }

    private struct SweepNearestHandler(
        BepuSharedState shared,
        bool planar,
        PhysicsQueryFilter filter,
        Vector3 startPos,
        Vector3 unitDir) : ISweepHitHandler
    {
        private readonly BepuSharedState _shared = shared;
        private readonly bool _planar = planar;
        private readonly PhysicsQueryFilter _filter = filter;
        private readonly Vector3 _startPos = startPos;
        private readonly Vector3 _unitDir = unitDir;

        public bool HasHit;
        public QueryHit Best;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool AllowTest(CollidableReference collidable) =>
            Matches(_shared, collidable, _planar, in _filter, out _);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool AllowTest(CollidableReference collidable, int childIndex) => true;

        public void OnHit(ref float maximumT, float t, Vector3 hitLocation, Vector3 hitNormal, CollidableReference collidable)
        {
            if (!Matches(_shared, collidable, _planar, in _filter, out var entity)) return;
            var nLen = hitNormal.Length();
            var unitN = nLen > 1e-6f ? hitNormal / nLen : -_unitDir;
            var hit = new QueryHit(entity, t, hitLocation, unitN);
            if (!HasHit || CompareHits(hit, Best) < 0)
            {
                HasHit = true;
                Best = hit;
                maximumT = t;
            }
        }

        public void OnHitAtZeroT(ref float maximumT, CollidableReference collidable)
        {
            if (!Matches(_shared, collidable, _planar, in _filter, out var entity)) return;
            var hit = new QueryHit(entity, 0f, _startPos, -_unitDir);
            if (!HasHit || CompareHits(hit, Best) < 0)
            {
                HasHit = true;
                Best = hit;
                maximumT = 0f;
            }
        }
    }

    private struct OverlapCollectHandler(
        BepuSharedState shared,
        bool planar,
        PhysicsQueryFilter filter,
        HashSet<Entity> found) : ISweepHitHandler
    {
        private readonly BepuSharedState _shared = shared;
        private readonly bool _planar = planar;
        private readonly PhysicsQueryFilter _filter = filter;
        private readonly HashSet<Entity> _found = found;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool AllowTest(CollidableReference collidable) =>
            Matches(_shared, collidable, _planar, in _filter, out _);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool AllowTest(CollidableReference collidable, int childIndex) => true;

        public void OnHit(ref float maximumT, float t, Vector3 hitLocation, Vector3 hitNormal, CollidableReference collidable)
        {
            if (t <= 1e-6f && Matches(_shared, collidable, _planar, in _filter, out var entity))
            {
                _found.Add(entity);
            }
        }

        public void OnHitAtZeroT(ref float maximumT, CollidableReference collidable)
        {
            if (Matches(_shared, collidable, _planar, in _filter, out var entity))
            {
                _found.Add(entity);
            }
        }
    }

    public static QueryHit? Raycast(
        BepuPhysicsWorld world,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        bool planar,
        PhysicsQueryFilter? filter)
    {
        var len = direction.Length();
        if (!float.IsFinite(len) || len < 1e-8f || !float.IsFinite(maxDistance) || maxDistance < 0f)
            return null;
        var unitDir = direction / len;
        var f = filter ?? PhysicsQueryFilter.All;
        var handler = new RayCollectHandler(world.Shared, planar, f, origin, unitDir, nearestOnly: true, hits: null);
        world.Simulation.RayCast(origin, unitDir, maxDistance, world.Pool, ref handler);
        return handler.HasHit ? handler.Best : null;
    }

    public static QueryHit[] RaycastAll(
        BepuPhysicsWorld world,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        bool planar,
        PhysicsQueryFilter? filter)
    {
        var len = direction.Length();
        if (!float.IsFinite(len) || len < 1e-8f || !float.IsFinite(maxDistance) || maxDistance < 0f)
            return [];
        var unitDir = direction / len;
        var f = filter ?? PhysicsQueryFilter.All;
        var raw = new List<QueryHit>();
        var handler = new RayCollectHandler(world.Shared, planar, f, origin, unitDir, nearestOnly: false, hits: raw);
        world.Simulation.RayCast(origin, unitDir, maxDistance, world.Pool, ref handler);
        if (raw.Count == 0) return [];

        var byEntity = new Dictionary<Entity, QueryHit>(raw.Count);
        foreach (var h in raw)
        {
            if (!byEntity.TryGetValue(h.Entity, out var prev) || CompareFloatTotal(h.Distance, prev.Distance) < 0)
            {
                byEntity[h.Entity] = h;
            }
        }
        var result = byEntity.Values.ToArray();
        Array.Sort(result, CompareHits);
        return result;
    }

    public static QueryHit? ShapeCast(
        BepuPhysicsWorld world,
        in QueryShape shape,
        in QueryPose pose,
        Vector3 direction,
        float maxDistance,
        bool planar,
        PhysicsQueryFilter? filter)
    {
        var len = direction.Length();
        if (!float.IsFinite(len) || len < 1e-8f || !float.IsFinite(maxDistance) || maxDistance < 0f)
            return null;
        var unitDir = direction / len;
        var f = filter ?? PhysicsQueryFilter.All;
        var rot = BepuPhysicsWorld.NormalizeOrIdentity(pose.Rotation);
        var vel = new BodyVelocity(unitDir, Vector3.Zero);
        var handler = new SweepNearestHandler(world.Shared, planar, f, pose.Translation, unitDir);

        switch (shape.Kind)
        {
            case ColliderShapeKind.Sphere:
                world.Simulation.Sweep(new Sphere(MathF.Max(MinDim, shape.Radius)), new RigidPose(pose.Translation, rot), vel, maxDistance, world.Pool, ref handler);
                break;
            case ColliderShapeKind.Box:
                world.Simulation.Sweep(
                    new Box(MathF.Max(MinDim, shape.HalfExtents.X) * 2f, MathF.Max(MinDim, shape.HalfExtents.Y) * 2f, MathF.Max(MinDim, shape.HalfExtents.Z) * 2f),
                    new RigidPose(pose.Translation, rot), vel, maxDistance, world.Pool, ref handler);
                break;
            case ColliderShapeKind.Capsule:
                world.Simulation.Sweep(new Capsule(MathF.Max(MinDim, shape.Radius), MathF.Max(MinDim, shape.HalfHeight) * 2f), new RigidPose(pose.Translation, rot), vel, maxDistance, world.Pool, ref handler);
                break;
            case ColliderShapeKind.Cylinder:
                world.Simulation.Sweep(new Cylinder(MathF.Max(MinDim, shape.Radius), MathF.Max(MinDim, shape.HalfHeight) * 2f), new RigidPose(pose.Translation, rot), vel, maxDistance, world.Pool, ref handler);
                break;
            case ColliderShapeKind.ConvexHull:
                if (shape.Vertices is null || !BepuShapes.TryBuildConvexHull(shape.Vertices, world.Pool, out var hull, out var center, out _))
                    return null;
                try
                {
                    var p = new RigidPose(pose.Translation + Vector3.Transform(center, rot), rot);
                    world.Simulation.Sweep(hull, p, vel, maxDistance, world.Pool, ref handler);
                }
                finally
                {
                    hull.Dispose(world.Pool);
                }
                break;
            default:
                return null;
        }

        return handler.HasHit ? handler.Best : null;
    }

    public static Entity[] OverlapShape(
        BepuPhysicsWorld world,
        in QueryShape shape,
        in QueryPose pose,
        bool planar,
        PhysicsQueryFilter? filter)
    {
        var f = filter ?? PhysicsQueryFilter.All;
        var rot = BepuPhysicsWorld.NormalizeOrIdentity(pose.Rotation);
        var found = new HashSet<Entity>();
        var handler = new OverlapCollectHandler(world.Shared, planar, f, found);
        var vel = new BodyVelocity(Vector3.Zero, Vector3.Zero);

        switch (shape.Kind)
        {
            case ColliderShapeKind.Sphere:
                world.Simulation.Sweep(new Sphere(MathF.Max(MinDim, shape.Radius)), new RigidPose(pose.Translation, rot), vel, 0f, world.Pool, ref handler);
                break;
            case ColliderShapeKind.Box:
                world.Simulation.Sweep(
                    new Box(MathF.Max(MinDim, shape.HalfExtents.X) * 2f, MathF.Max(MinDim, shape.HalfExtents.Y) * 2f, MathF.Max(MinDim, shape.HalfExtents.Z) * 2f),
                    new RigidPose(pose.Translation, rot), vel, 0f, world.Pool, ref handler);
                break;
            case ColliderShapeKind.Capsule:
                world.Simulation.Sweep(new Capsule(MathF.Max(MinDim, shape.Radius), MathF.Max(MinDim, shape.HalfHeight) * 2f), new RigidPose(pose.Translation, rot), vel, 0f, world.Pool, ref handler);
                break;
            case ColliderShapeKind.Cylinder:
                world.Simulation.Sweep(new Cylinder(MathF.Max(MinDim, shape.Radius), MathF.Max(MinDim, shape.HalfHeight) * 2f), new RigidPose(pose.Translation, rot), vel, 0f, world.Pool, ref handler);
                break;
            case ColliderShapeKind.ConvexHull:
                if (shape.Vertices is null || !BepuShapes.TryBuildConvexHull(shape.Vertices, world.Pool, out var hull, out var center, out _))
                    return [];
                try
                {
                    var p = new RigidPose(pose.Translation + Vector3.Transform(center, rot), rot);
                    world.Simulation.Sweep(hull, p, vel, 0f, world.Pool, ref handler);
                }
                finally
                {
                    hull.Dispose(world.Pool);
                }
                break;
            default:
                return [];
        }

        return SortEntities(found);
    }

    public static Entity[] OverlapPoint(
        BepuPhysicsWorld world,
        Vector3 point,
        bool planar,
        PhysicsQueryFilter? filter)
    {
        if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z))
            return [];
        var f = filter ?? PhysicsQueryFilter.All;
        var found = new HashSet<Entity>();
        var handler = new OverlapCollectHandler(world.Shared, planar, f, found);
        world.Simulation.Sweep(new Sphere(PointProbeRadius), new RigidPose(point, Quaternion.Identity), default, 0f, world.Pool, ref handler);
        return SortEntities(found);
    }

    public static QueryHit2D? ShapeCast2D(
        BepuPhysicsWorld world,
        in QueryShape2D shape,
        in QueryPose2D pose,
        Vector2 direction,
        float maxDistance,
        PhysicsQueryFilter? filter)
    {
        var pose3 = ToPose3D(in pose);
        var dir3 = new Vector3(direction.X, direction.Y, 0f);
        if (shape.Kind == ColliderShape2DKind.Polygon)
        {
            var len = dir3.Length();
            if (!float.IsFinite(len) || len < 1e-8f || !float.IsFinite(maxDistance) || maxDistance < 0f)
                return null;
            if (shape.Vertices is null || !BepuShapes.TryBuildPolygon2DHull(shape.Vertices, world.Pool, out var hull, out var center, out _))
                return null;
            try
            {
                center.Z = 0f;
                var unitDir = dir3 / len;
                var handler = new SweepNearestHandler(world.Shared, true, filter ?? PhysicsQueryFilter.All, pose3.Translation, unitDir);
                var p = new RigidPose(pose3.Translation + Vector3.Transform(center, pose3.Rotation), pose3.Rotation);
                world.Simulation.Sweep(hull, p, new BodyVelocity(unitDir, Vector3.Zero), maxDistance, world.Pool, ref handler);
                return handler.HasHit ? ToHit2D(handler.Best) : null;
            }
            finally
            {
                hull.Dispose(world.Pool);
            }
        }
        var hit = ShapeCast(world, Lift2DShape(in shape), in pose3, dir3, maxDistance, planar: true, filter);
        return hit.HasValue ? ToHit2D(hit.Value) : null;
    }

    public static Entity[] OverlapShape2D(
        BepuPhysicsWorld world,
        in QueryShape2D shape,
        in QueryPose2D pose,
        PhysicsQueryFilter? filter)
    {
        var pose3 = ToPose3D(in pose);
        if (shape.Kind == ColliderShape2DKind.Polygon)
        {
            if (shape.Vertices is null || !BepuShapes.TryBuildPolygon2DHull(shape.Vertices, world.Pool, out var hull, out var center, out _))
                return [];
            try
            {
                center.Z = 0f;
                var found = new HashSet<Entity>();
                var handler = new OverlapCollectHandler(world.Shared, true, filter ?? PhysicsQueryFilter.All, found);
                var p = new RigidPose(pose3.Translation + Vector3.Transform(center, pose3.Rotation), pose3.Rotation);
                world.Simulation.Sweep(hull, p, default, 0f, world.Pool, ref handler);
                return SortEntities(found);
            }
            finally
            {
                hull.Dispose(world.Pool);
            }
        }
        return OverlapShape(world, Lift2DShape(in shape), in pose3, planar: true, filter);
    }

    public static QueryHit2D ToHit2D(in QueryHit h) =>
        new(h.Entity, h.Distance, new Vector2(h.Point.X, h.Point.Y), new Vector2(h.Normal.X, h.Normal.Y));

    private static QueryPose ToPose3D(in QueryPose2D p)
    {
        var half = p.Angle * 0.5f;
        return new QueryPose(
            new Vector3(p.Translation.X, p.Translation.Y, 0f),
            new Quaternion(0f, 0f, MathF.Sin(half), MathF.Cos(half)));
    }

    private static QueryShape Lift2DShape(in QueryShape2D s) => s.Kind switch
    {
        ColliderShape2DKind.Circle => QueryShape.Sphere(s.Radius),
        ColliderShape2DKind.Box => QueryShape.Box(s.HalfExtents.X, s.HalfExtents.Y, PhysicsConstants.PlanarHalfDepth),
        ColliderShape2DKind.Capsule => QueryShape.Capsule(s.Radius, s.HalfHeight),
        _ => QueryShape.Sphere(s.Radius),
    };

    private static Entity[] SortEntities(HashSet<Entity> found)
    {
        if (found.Count == 0) return [];
        var arr = found.ToArray();
        Array.Sort(arr, static (a, b) => a.Raw.CompareTo(b.Raw));
        return arr;
    }
}

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Native;

namespace Icicle.Physics.Jolt;

internal static unsafe partial class NativeJoltBindings
{
    private const string LibraryName = "icicle_jolt";
    private const string EnvVar = "ICICLE_JOLT_LIB";
    private static nint s_loadedHandle;

    static NativeJoltBindings()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeJoltBindings).Assembly, ResolveLibrary);
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal))
            return 0;

        var existing = Volatile.Read(ref s_loadedHandle);
        if (existing != 0)
            return existing;

        var loaded = LoadLibrary();
        var prior = Interlocked.CompareExchange(ref s_loadedHandle, loaded, 0);
        if (prior != 0)
        {
            if (loaded != 0)
                NativeLibrary.Free(loaded);
            return prior;
        }
        return loaded;
    }

    private static nint LoadLibrary()
    {
        var fileName = NativeLibSearch.PlatformFileName(LibraryName);
        var fromEnv = NativeLibSearch.EnvOverridePath(LibraryName, EnvVar);
        if (fromEnv is not null)
            return NativeLibrary.Load(fromEnv);

        var baseDir = AppContext.BaseDirectory;
        var besideExe = Path.Combine(baseDir, fileName);
        if (File.Exists(besideExe) && NativeLibrary.TryLoad(besideExe, out var baseHandle))
            return baseHandle;

        var ridPath = Path.Combine(baseDir, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", fileName);
        if (File.Exists(ridPath) && NativeLibrary.TryLoad(ridPath, out var ridHandle))
            return ridHandle;

        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            foreach (var candidate in new[]
            {
                Path.Combine(dir.FullName, "Native", "Build", fileName),
                Path.Combine(dir.FullName, "Native", "Build", "Release", fileName),
                Path.Combine(dir.FullName, "IcicleEngine", "Native", "Build", fileName),
                Path.Combine(dir.FullName, "IcicleEngine", "Native", "Build", "Release", fileName),
            })
            {
                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var devHandle))
                    return devHandle;
            }
        }

        return NativeLibSearch.Load(LibraryName, EnvVar);
    }

    [LibraryImport(LibraryName)]
    internal static partial uint ij_version();

    [LibraryImport(LibraryName)]
    internal static partial uint ij_world_create(
        uint maxBodies,
        uint maxBodyPairs,
        uint maxContactConstraints,
        int workerThreads,
        uint velocityIterations,
        uint positionIterations);

    [LibraryImport(LibraryName)]
    internal static partial void ij_world_destroy(uint world);

    [LibraryImport(LibraryName)]
    internal static partial void ij_world_set_gravity(uint world, float gx, float gy, float gz);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_body_create(uint world, IjBodyDesc* desc, float* hullVerts, uint hullVertCount);

    [LibraryImport(LibraryName)]
    internal static partial void ij_body_destroy(uint world, uint bodyHandle);

    [LibraryImport(LibraryName)]
    internal static partial void ij_body_set_pose(uint world, uint bodyHandle, float px, float py, float pz, float qx, float qy, float qz, float qw, uint activate);

    [LibraryImport(LibraryName)]
    internal static partial void ij_body_set_velocity(uint world, uint bodyHandle, float lx, float ly, float lz, float ax, float ay, float az, uint activate);

    [LibraryImport(LibraryName)]
    internal static partial void ij_body_move_kinematic(uint world, uint bodyHandle, float px, float py, float pz, float qx, float qy, float qz, float qw, float dt);

    [LibraryImport(LibraryName)]
    internal static partial void ij_body_add_force(uint world, uint bodyHandle, float fx, float fy, float fz, float tx, float ty, float tz);

    [LibraryImport(LibraryName)]
    internal static partial void ij_body_add_impulse(uint world, uint bodyHandle, float lx, float ly, float lz, float ax, float ay, float az);

    [LibraryImport(LibraryName)]
    internal static partial void ij_body_set_dynamic_props(uint world, uint bodyHandle, IjDynamicProps* props);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_body_get_info(uint world, uint bodyHandle, IjBodyState* outState);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_joint_create(uint world, IjJointDesc* desc);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_joint_update_motor(uint world, uint jointHandle, float target, float maxForce, uint positionMode);

    [LibraryImport(LibraryName)]
    internal static partial void ij_joint_destroy(uint world, uint jointHandle);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_character_create(uint world, IjCharacterDesc* desc, float px, float py, float pz);

    [LibraryImport(LibraryName)]
    internal static partial void ij_character_destroy(uint world, uint charHandle);

    [LibraryImport(LibraryName)]
    internal static partial void ij_character_prepare(uint world, uint charHandle, IjCharacterInput* input);

    [LibraryImport(LibraryName)]
    internal static partial void ij_world_step(uint world, float dt, int collisionSteps);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_world_capture(uint world, uint image);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_world_go_back(uint world, uint image);

    [LibraryImport(LibraryName)]
    internal static partial void ij_world_drop_image(uint world, uint image);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_world_copy_active_states(uint world, IjBodyState* outBuf, uint capacity);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_world_copy_all_states(uint world, IjBodyState* outBuf, uint capacity);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_world_copy_character_results(uint world, IjCharacterResult* outBuf, uint capacity);

    [LibraryImport(LibraryName)]
    internal static partial void ij_world_get_event_counts(uint world, uint* outStarted, uint* outEnded);

    [LibraryImport(LibraryName)]
    internal static partial void ij_world_drain_events(uint world, IjContactEvent* outStarted, uint capStarted, IjContactEndEvent* outEnded, uint capEnded);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_world_get_stats(uint world, IjWorldStats* outStats);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_query_raycast(uint world, IjRayQuery* q, ulong* excludeEntities, uint excludeCount, IjQueryHit* outHits, uint capacity);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_query_shape_cast(uint world, IjShapeCastQuery* q, float* hullVerts, uint hullVertCount, ulong* excludeEntities, uint excludeCount, IjQueryHit* outHit);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_query_overlap_shape(uint world, IjOverlapShapeQuery* q, float* hullVerts, uint hullVertCount, ulong* excludeEntities, uint excludeCount, ulong* outEntities, uint capacity);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_query_overlap_point(uint world, float px, float py, float pz, uint isPlanar, uint mask, uint includeSensors, ulong* excludeEntities, uint excludeCount, ulong* outEntities, uint capacity);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_query_raycast_batch(uint world, IjRaycastRequest* reqs, uint count, IjQueryHit* outHits, byte* outHitFlags);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_query_shape_cast_batch(uint world, IjShapeCastRequest* reqs, uint count, IjQueryHit* outHits, byte* outHitFlags);

    [LibraryImport(LibraryName)]
    internal static partial uint ij_query_overlap_shape_batch(uint world, IjOverlapShapeRequest* reqs, uint count, ulong* outEntities, uint entityCap, uint* outOffsets, uint* outCounts);
}

/// <summary>Native desktop <see cref="IJoltBridge"/> bound via <see cref="LibraryImportAttribute"/>.</summary>
public sealed unsafe class NativeJoltBridge : IJoltBridge
{
    public static NativeJoltBridge Shared { get; } = new();

    private NativeJoltBridge() { }

    public uint Version() => NativeJoltBindings.ij_version();

    public uint WorldCreate(uint maxBodies, uint maxBodyPairs, uint maxContactConstraints, int workerThreads, uint velocityIterations, uint positionIterations) =>
        NativeJoltBindings.ij_world_create(maxBodies, maxBodyPairs, maxContactConstraints, workerThreads, velocityIterations, positionIterations);

    public void WorldDestroy(uint world) => NativeJoltBindings.ij_world_destroy(world);

    public void WorldSetGravity(uint world, float gx, float gy, float gz) =>
        NativeJoltBindings.ij_world_set_gravity(world, gx, gy, gz);

    private static void ValidateHullSpan(ReadOnlySpan<float> hullVerts, uint hullVertCount, uint shapeKind, uint isPlanar)
    {
        if (hullVertCount == 0u) return;
        var dims = isPlanar != 0u ? 2L : shapeKind == (uint)ColliderShapeKind.HeightField ? 1L : 3L;
        if ((long)hullVerts.Length < hullVertCount * dims)
            throw new ArgumentException($"Hull vertex span length ({hullVerts.Length}) is smaller than required ({hullVertCount} * {dims}).", nameof(hullVerts));
    }

    public uint BodyCreate(uint world, in IjBodyDesc desc, ReadOnlySpan<float> hullVerts, uint hullVertCount)
    {
        ValidateHullSpan(hullVerts, hullVertCount, desc.ShapeKind, desc.IsPlanar);
        fixed (IjBodyDesc* d = &desc)
        fixed (float* hv = hullVerts)
        {
            return NativeJoltBindings.ij_body_create(world, d, hullVerts.IsEmpty ? null : hv, hullVertCount);
        }
    }

    public void BodyDestroy(uint world, uint bodyHandle) => NativeJoltBindings.ij_body_destroy(world, bodyHandle);

    public void BodySetPose(uint world, uint bodyHandle, float px, float py, float pz, float qx, float qy, float qz, float qw, uint activate) =>
        NativeJoltBindings.ij_body_set_pose(world, bodyHandle, px, py, pz, qx, qy, qz, qw, activate);

    public void BodySetVelocity(uint world, uint bodyHandle, float lx, float ly, float lz, float ax, float ay, float az, uint activate) =>
        NativeJoltBindings.ij_body_set_velocity(world, bodyHandle, lx, ly, lz, ax, ay, az, activate);

    public void BodyMoveKinematic(uint world, uint bodyHandle, float px, float py, float pz, float qx, float qy, float qz, float qw, float dt) =>
        NativeJoltBindings.ij_body_move_kinematic(world, bodyHandle, px, py, pz, qx, qy, qz, qw, dt);

    public void BodyAddForce(uint world, uint bodyHandle, float fx, float fy, float fz, float tx, float ty, float tz) =>
        NativeJoltBindings.ij_body_add_force(world, bodyHandle, fx, fy, fz, tx, ty, tz);

    public void BodyAddImpulse(uint world, uint bodyHandle, float lx, float ly, float lz, float ax, float ay, float az) =>
        NativeJoltBindings.ij_body_add_impulse(world, bodyHandle, lx, ly, lz, ax, ay, az);

    public void BodySetDynamicProps(uint world, uint bodyHandle, in IjDynamicProps props)
    {
        fixed (IjDynamicProps* p = &props)
            NativeJoltBindings.ij_body_set_dynamic_props(world, bodyHandle, p);
    }

    public bool BodyGetInfo(uint world, uint bodyHandle, out IjBodyState state)
    {
        Unsafe.SkipInit(out state);
        fixed (IjBodyState* s = &state)
            return NativeJoltBindings.ij_body_get_info(world, bodyHandle, s) != 0u;
    }

    public uint JointCreate(uint world, in IjJointDesc desc)
    {
        fixed (IjJointDesc* d = &desc)
            return NativeJoltBindings.ij_joint_create(world, d);
    }

    public bool JointUpdateMotor(uint world, uint jointHandle, float target, float maxForce, uint positionMode) =>
        NativeJoltBindings.ij_joint_update_motor(world, jointHandle, target, maxForce, positionMode) != 0u;

    public void JointDestroy(uint world, uint jointHandle) => NativeJoltBindings.ij_joint_destroy(world, jointHandle);

    public uint CharacterCreate(uint world, in IjCharacterDesc desc, float px, float py, float pz)
    {
        fixed (IjCharacterDesc* d = &desc)
            return NativeJoltBindings.ij_character_create(world, d, px, py, pz);
    }

    public void CharacterDestroy(uint world, uint charHandle) => NativeJoltBindings.ij_character_destroy(world, charHandle);

    public void CharacterPrepare(uint world, uint charHandle, in IjCharacterInput input)
    {
        fixed (IjCharacterInput* i = &input)
            NativeJoltBindings.ij_character_prepare(world, charHandle, i);
    }

    public void WorldStep(uint world, float dt, int collisionSteps) =>
        NativeJoltBindings.ij_world_step(world, dt, collisionSteps);

    public uint WorldCapture(uint world, uint image) => NativeJoltBindings.ij_world_capture(world, image);

    public bool WorldGoBack(uint world, uint image) => NativeJoltBindings.ij_world_go_back(world, image) != 0u;

    public void WorldDropImage(uint world, uint image) => NativeJoltBindings.ij_world_drop_image(world, image);

    public uint WorldCopyActiveStates(uint world, Span<IjBodyState> destination)
    {
        fixed (IjBodyState* p = destination)
            return NativeJoltBindings.ij_world_copy_active_states(world, destination.IsEmpty ? null : p, (uint)destination.Length);
    }

    public uint WorldCopyAllStates(uint world, Span<IjBodyState> destination)
    {
        fixed (IjBodyState* p = destination)
            return NativeJoltBindings.ij_world_copy_all_states(world, destination.IsEmpty ? null : p, (uint)destination.Length);
    }

    public uint WorldCopyCharacterResults(uint world, Span<IjCharacterResult> destination)
    {
        fixed (IjCharacterResult* p = destination)
            return NativeJoltBindings.ij_world_copy_character_results(world, destination.IsEmpty ? null : p, (uint)destination.Length);
    }

    public void WorldGetEventCounts(uint world, out uint started, out uint ended)
    {
        uint s = 0u, e = 0u;
        NativeJoltBindings.ij_world_get_event_counts(world, &s, &e);
        started = s;
        ended = e;
    }

    public void WorldDrainEvents(uint world, Span<IjContactEvent> started, Span<IjContactEndEvent> ended)
    {
        fixed (IjContactEvent* sp = started)
        fixed (IjContactEndEvent* ep = ended)
        {
            NativeJoltBindings.ij_world_drain_events(
                world,
                started.IsEmpty ? null : sp, (uint)started.Length,
                ended.IsEmpty ? null : ep, (uint)ended.Length);
        }
    }

    public bool WorldGetStats(uint world, out IjWorldStats stats)
    {
        Unsafe.SkipInit(out stats);
        fixed (IjWorldStats* s = &stats)
            return NativeJoltBindings.ij_world_get_stats(world, s) != 0u;
    }

    public uint QueryRaycast(uint world, in IjRayQuery query, ReadOnlySpan<ulong> excludeEntities, Span<IjQueryHit> hits)
    {
        fixed (IjRayQuery* q = &query)
        fixed (ulong* ex = excludeEntities)
        fixed (IjQueryHit* h = hits)
        {
            return NativeJoltBindings.ij_query_raycast(
                world, q,
                excludeEntities.IsEmpty ? null : ex, (uint)excludeEntities.Length,
                hits.IsEmpty ? null : h, (uint)hits.Length);
        }
    }

    public bool QueryShapeCast(uint world, in IjShapeCastQuery query, ReadOnlySpan<float> hullVerts, uint hullVertCount, ReadOnlySpan<ulong> excludeEntities, out IjQueryHit hit)
    {
        ValidateHullSpan(hullVerts, hullVertCount, query.ShapeKind, query.IsPlanar);
        Unsafe.SkipInit(out hit);
        fixed (IjShapeCastQuery* q = &query)
        fixed (float* hv = hullVerts)
        fixed (ulong* ex = excludeEntities)
        fixed (IjQueryHit* h = &hit)
        {
            return NativeJoltBindings.ij_query_shape_cast(
                world, q,
                hullVerts.IsEmpty ? null : hv, hullVertCount,
                excludeEntities.IsEmpty ? null : ex, (uint)excludeEntities.Length,
                h) != 0u;
        }
    }

    public uint QueryOverlapShape(uint world, in IjOverlapShapeQuery query, ReadOnlySpan<float> hullVerts, uint hullVertCount, ReadOnlySpan<ulong> excludeEntities, Span<ulong> entities)
    {
        ValidateHullSpan(hullVerts, hullVertCount, query.ShapeKind, query.IsPlanar);
        fixed (IjOverlapShapeQuery* q = &query)
        fixed (float* hv = hullVerts)
        fixed (ulong* ex = excludeEntities)
        fixed (ulong* o = entities)
        {
            return NativeJoltBindings.ij_query_overlap_shape(
                world, q,
                hullVerts.IsEmpty ? null : hv, hullVertCount,
                excludeEntities.IsEmpty ? null : ex, (uint)excludeEntities.Length,
                entities.IsEmpty ? null : o, (uint)entities.Length);
        }
    }

    public uint QueryOverlapPoint(uint world, float px, float py, float pz, uint isPlanar, uint mask, uint includeSensors, ReadOnlySpan<ulong> excludeEntities, Span<ulong> entities)
    {
        fixed (ulong* ex = excludeEntities)
        fixed (ulong* o = entities)
        {
            return NativeJoltBindings.ij_query_overlap_point(
                world, px, py, pz, isPlanar, mask, includeSensors,
                excludeEntities.IsEmpty ? null : ex, (uint)excludeEntities.Length,
                entities.IsEmpty ? null : o, (uint)entities.Length);
        }
    }

    public uint QueryRaycastBatch(uint world, ReadOnlySpan<IjRaycastRequest> requests, Span<IjQueryHit> hits, Span<byte> hitFlags)
    {
        if (requests.IsEmpty) return 0u;
        if (hits.Length < requests.Length)
            throw new ArgumentException($"Hit span length ({hits.Length}) is smaller than request count ({requests.Length}).", nameof(hits));
        if (hitFlags.Length < requests.Length)
            throw new ArgumentException($"Hit flag span length ({hitFlags.Length}) is smaller than request count ({requests.Length}).", nameof(hitFlags));
        fixed (IjRaycastRequest* r = requests)
        fixed (IjQueryHit* h = hits)
        fixed (byte* f = hitFlags)
        {
            return NativeJoltBindings.ij_query_raycast_batch(world, r, (uint)requests.Length, h, f);
        }
    }

    public uint QueryShapeCastBatch(uint world, ReadOnlySpan<IjShapeCastRequest> requests, Span<IjQueryHit> hits, Span<byte> hitFlags)
    {
        if (requests.IsEmpty) return 0u;
        if (hits.Length < requests.Length)
            throw new ArgumentException($"Hit span length ({hits.Length}) is smaller than request count ({requests.Length}).", nameof(hits));
        if (hitFlags.Length < requests.Length)
            throw new ArgumentException($"Hit flag span length ({hitFlags.Length}) is smaller than request count ({requests.Length}).", nameof(hitFlags));
        fixed (IjShapeCastRequest* r = requests)
        fixed (IjQueryHit* h = hits)
        fixed (byte* f = hitFlags)
        {
            return NativeJoltBindings.ij_query_shape_cast_batch(world, r, (uint)requests.Length, h, f);
        }
    }

    public uint QueryOverlapShapeBatch(uint world, ReadOnlySpan<IjOverlapShapeRequest> requests, Span<ulong> entities, Span<uint> offsets, Span<uint> counts)
    {
        if (requests.IsEmpty) return 0u;
        if (!offsets.IsEmpty && offsets.Length < requests.Length)
            throw new ArgumentException($"Offset span length ({offsets.Length}) is smaller than request count ({requests.Length}).", nameof(offsets));
        if (!counts.IsEmpty && counts.Length < requests.Length)
            throw new ArgumentException($"Count span length ({counts.Length}) is smaller than request count ({requests.Length}).", nameof(counts));
        fixed (IjOverlapShapeRequest* r = requests)
        fixed (ulong* e = entities)
        fixed (uint* o = offsets)
        fixed (uint* c = counts)
        {
            return NativeJoltBindings.ij_query_overlap_shape_batch(
                world, r, (uint)requests.Length,
                entities.IsEmpty ? null : e, (uint)entities.Length,
                offsets.IsEmpty ? null : o,
                counts.IsEmpty ? null : c);
        }
    }
}

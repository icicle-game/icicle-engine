using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace Icicle.Physics.Jolt;

/// <summary>
/// Browser WebAssembly <see cref="IJoltBridge"/> talking directly to <c>icicle-browser.js</c>
/// over <see cref="JSType.MemoryView"/> so non-physics Web bundles omit Jolt entirely.
/// </summary>
[SupportedOSPlatform("browser")]
public sealed partial class BrowserJoltBridge : IJoltBridge
{
    private const string ModuleName = "icicle-browser";
    private static readonly BrowserJoltBridge Shared = new();

    private BrowserJoltBridge() { }

    /// <summary>Imports the browser bridge module on demand and instantiates <c>icicle-jolt.wasm</c>, both of the bundle at <paramref name="rootUrl"/>.</summary>
    public static async Task<IJoltBridge> LoadAsync(string rootUrl)
    {
        await JSHost.ImportAsync(ModuleName, rootUrl + "icicle-browser.js").ConfigureAwait(false);
        await JoltLoadAsync(rootUrl + "icicle-jolt.wasm").ConfigureAwait(false);
        return Shared;
    }

    // Synchronous JSImport MemoryView calls only read from input spans and never mutate them.
    private static Span<byte> ReadOnlyView<T>(in T value) where T : unmanaged =>
        MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref Unsafe.AsRef(in value), 1));

    private static Span<byte> ReadOnlyView<T>(ReadOnlySpan<T> span) where T : unmanaged =>
        span.IsEmpty ? Span<byte>.Empty : MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(span), span.Length));

    private static Span<byte> WriteView<T>(ref T value) where T : unmanaged =>
        MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1));

    private static Span<byte> WriteView<T>(Span<T> span) where T : unmanaged =>
        span.IsEmpty ? Span<byte>.Empty : MemoryMarshal.AsBytes(span);

    private static int I(uint value) => unchecked((int)value);
    private static uint U(int value) => unchecked((uint)value);

    public uint Version() => U(JoltVersion());

    public uint WorldCreate(uint maxBodies, uint maxBodyPairs, uint maxContactConstraints, int workerThreads, uint velocityIterations, uint positionIterations) =>
        U(JoltWorldCreate(I(maxBodies), I(maxBodyPairs), I(maxContactConstraints), workerThreads, I(velocityIterations), I(positionIterations)));

    public void WorldDestroy(uint world) => JoltWorldDestroy(I(world));

    public void WorldSetGravity(uint world, float gx, float gy, float gz) =>
        JoltWorldSetGravity(I(world), gx, gy, gz);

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
        return U(JoltBodyCreate(I(world), ReadOnlyView(in desc), ReadOnlyView(hullVerts), I(hullVertCount)));
    }

    public void BodyDestroy(uint world, uint bodyHandle) => JoltBodyDestroy(I(world), I(bodyHandle));

    public void BodySetPose(uint world, uint bodyHandle, float px, float py, float pz, float qx, float qy, float qz, float qw, uint activate) =>
        JoltBodySetPose(I(world), I(bodyHandle), px, py, pz, qx, qy, qz, qw, I(activate));

    public void BodySetVelocity(uint world, uint bodyHandle, float lx, float ly, float lz, float ax, float ay, float az, uint activate) =>
        JoltBodySetVelocity(I(world), I(bodyHandle), lx, ly, lz, ax, ay, az, I(activate));

    public void BodyMoveKinematic(uint world, uint bodyHandle, float px, float py, float pz, float qx, float qy, float qz, float qw, float dt) =>
        JoltBodyMoveKinematic(I(world), I(bodyHandle), px, py, pz, qx, qy, qz, qw, dt);

    public void BodyAddForce(uint world, uint bodyHandle, float fx, float fy, float fz, float tx, float ty, float tz) =>
        JoltBodyAddForce(I(world), I(bodyHandle), fx, fy, fz, tx, ty, tz);

    public void BodyAddImpulse(uint world, uint bodyHandle, float lx, float ly, float lz, float ax, float ay, float az) =>
        JoltBodyAddImpulse(I(world), I(bodyHandle), lx, ly, lz, ax, ay, az);

    public void BodySetDynamicProps(uint world, uint bodyHandle, in IjDynamicProps props) =>
        JoltBodySetDynamicProps(I(world), I(bodyHandle), ReadOnlyView(in props));

    public bool BodyGetInfo(uint world, uint bodyHandle, out IjBodyState state)
    {
        state = default;
        return JoltBodyGetInfo(I(world), I(bodyHandle), WriteView(ref state)) != 0;
    }

    public uint JointCreate(uint world, in IjJointDesc desc) =>
        U(JoltJointCreate(I(world), ReadOnlyView(in desc)));

    public bool JointUpdateMotor(uint world, uint jointHandle, float target, float maxForce, uint positionMode) =>
        JoltJointUpdateMotor(I(world), I(jointHandle), target, maxForce, I(positionMode)) != 0;

    public void JointDestroy(uint world, uint jointHandle) => JoltJointDestroy(I(world), I(jointHandle));

    public uint CharacterCreate(uint world, in IjCharacterDesc desc, float px, float py, float pz) =>
        U(JoltCharacterCreate(I(world), ReadOnlyView(in desc), px, py, pz));

    public void CharacterDestroy(uint world, uint charHandle) => JoltCharacterDestroy(I(world), I(charHandle));

    public void CharacterPrepare(uint world, uint charHandle, in IjCharacterInput input) =>
        JoltCharacterPrepare(I(world), I(charHandle), ReadOnlyView(in input));

    public void WorldStep(uint world, float dt, int collisionSteps) =>
        JoltWorldStep(I(world), dt, collisionSteps);

    public uint WorldCapture(uint world, uint image) => U(JoltWorldCapture(I(world), I(image)));

    public bool WorldGoBack(uint world, uint image) => JoltWorldGoBack(I(world), I(image)) != 0;

    public void WorldDropImage(uint world, uint image) => JoltWorldDropImage(I(world), I(image));

    public uint WorldCopyActiveStates(uint world, Span<IjBodyState> destination) =>
        U(JoltWorldCopyActiveStates(I(world), WriteView(destination), destination.Length));

    public uint WorldCopyAllStates(uint world, Span<IjBodyState> destination) =>
        U(JoltWorldCopyAllStates(I(world), WriteView(destination), destination.Length));

    public uint WorldCopyCharacterResults(uint world, Span<IjCharacterResult> destination) =>
        U(JoltWorldCopyCharacterResults(I(world), WriteView(destination), destination.Length));

    public void WorldGetEventCounts(uint world, out uint started, out uint ended)
    {
        Span<uint> counts = stackalloc uint[2];
        JoltWorldGetEventCounts(I(world), MemoryMarshal.AsBytes(counts));
        started = counts[0];
        ended = counts[1];
    }

    public void WorldDrainEvents(uint world, Span<IjContactEvent> started, Span<IjContactEndEvent> ended) =>
        JoltWorldDrainEvents(I(world), WriteView(started), started.Length, WriteView(ended), ended.Length);

    public bool WorldGetStats(uint world, out IjWorldStats stats)
    {
        stats = default;
        return JoltWorldGetStats(I(world), WriteView(ref stats)) != 0;
    }

    public uint QueryRaycast(uint world, in IjRayQuery query, ReadOnlySpan<ulong> excludeEntities, Span<IjQueryHit> hits) =>
        U(JoltQueryRaycast(I(world), ReadOnlyView(in query), ReadOnlyView(excludeEntities), excludeEntities.Length, WriteView(hits), hits.Length));

    public bool QueryShapeCast(uint world, in IjShapeCastQuery query, ReadOnlySpan<float> hullVerts, uint hullVertCount, ReadOnlySpan<ulong> excludeEntities, out IjQueryHit hit)
    {
        ValidateHullSpan(hullVerts, hullVertCount, query.ShapeKind, query.IsPlanar);
        hit = default;
        return JoltQueryShapeCast(I(world), ReadOnlyView(in query), ReadOnlyView(hullVerts), I(hullVertCount), ReadOnlyView(excludeEntities), excludeEntities.Length, WriteView(ref hit)) != 0;
    }

    public uint QueryOverlapShape(uint world, in IjOverlapShapeQuery query, ReadOnlySpan<float> hullVerts, uint hullVertCount, ReadOnlySpan<ulong> excludeEntities, Span<ulong> entities)
    {
        ValidateHullSpan(hullVerts, hullVertCount, query.ShapeKind, query.IsPlanar);
        return U(JoltQueryOverlapShape(I(world), ReadOnlyView(in query), ReadOnlyView(hullVerts), I(hullVertCount), ReadOnlyView(excludeEntities), excludeEntities.Length, WriteView(entities), entities.Length));
    }

    public uint QueryOverlapPoint(uint world, float px, float py, float pz, uint isPlanar, uint mask, uint includeSensors, ReadOnlySpan<ulong> excludeEntities, Span<ulong> entities) =>
        U(JoltQueryOverlapPoint(I(world), px, py, pz, I(isPlanar), I(mask), I(includeSensors), ReadOnlyView(excludeEntities), excludeEntities.Length, WriteView(entities), entities.Length));

    public uint QueryRaycastBatch(uint world, ReadOnlySpan<IjRaycastRequest> requests, Span<IjQueryHit> hits, Span<byte> hitFlags)
    {
        if (requests.IsEmpty) return 0u;
        if (hits.Length < requests.Length)
            throw new ArgumentException($"Hit span length ({hits.Length}) is smaller than request count ({requests.Length}).", nameof(hits));
        if (hitFlags.Length < requests.Length)
            throw new ArgumentException($"Hit flag span length ({hitFlags.Length}) is smaller than request count ({requests.Length}).", nameof(hitFlags));
        return U(JoltQueryRaycastBatch(
            I(world),
            ReadOnlyView(requests),
            requests.Length,
            WriteView(hits[..requests.Length]),
            hitFlags[..requests.Length]));
    }

    public uint QueryShapeCastBatch(uint world, ReadOnlySpan<IjShapeCastRequest> requests, Span<IjQueryHit> hits, Span<byte> hitFlags)
    {
        if (requests.IsEmpty) return 0u;
        if (hits.Length < requests.Length)
            throw new ArgumentException($"Hit span length ({hits.Length}) is smaller than request count ({requests.Length}).", nameof(hits));
        if (hitFlags.Length < requests.Length)
            throw new ArgumentException($"Hit flag span length ({hitFlags.Length}) is smaller than request count ({requests.Length}).", nameof(hitFlags));
        return U(JoltQueryShapeCastBatch(
            I(world),
            ReadOnlyView(requests),
            requests.Length,
            WriteView(hits[..requests.Length]),
            hitFlags[..requests.Length]));
    }

    public uint QueryOverlapShapeBatch(uint world, ReadOnlySpan<IjOverlapShapeRequest> requests, Span<ulong> entities, Span<uint> offsets, Span<uint> counts)
    {
        if (requests.IsEmpty) return 0u;
        if (!offsets.IsEmpty && offsets.Length < requests.Length)
            throw new ArgumentException($"Offset span length ({offsets.Length}) is smaller than request count ({requests.Length}).", nameof(offsets));
        if (!counts.IsEmpty && counts.Length < requests.Length)
            throw new ArgumentException($"Count span length ({counts.Length}) is smaller than request count ({requests.Length}).", nameof(counts));
        var offsetSlice = offsets.IsEmpty ? Span<uint>.Empty : offsets[..requests.Length];
        var countSlice = counts.IsEmpty ? Span<uint>.Empty : counts[..requests.Length];
        return U(JoltQueryOverlapShapeBatch(
            I(world),
            ReadOnlyView(requests),
            requests.Length,
            WriteView(entities),
            entities.Length,
            WriteView(offsetSlice),
            WriteView(countSlice)));
    }

    [JSImport("joltLoad", ModuleName)]
    private static partial Task JoltLoadAsync(string wasmUrl);

    [JSImport("joltVersion", ModuleName)]
    private static partial int JoltVersion();

    [JSImport("joltWorldCreate", ModuleName)]
    private static partial int JoltWorldCreate(int maxBodies, int maxBodyPairs, int maxContactConstraints, int workerThreads, int velocityIterations, int positionIterations);

    [JSImport("joltWorldDestroy", ModuleName)]
    private static partial void JoltWorldDestroy(int world);

    [JSImport("joltWorldSetGravity", ModuleName)]
    private static partial void JoltWorldSetGravity(int world, float gx, float gy, float gz);

    [JSImport("joltBodyCreate", ModuleName)]
    private static partial int JoltBodyCreate(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> descBytes, [JSMarshalAs<JSType.MemoryView>] Span<byte> hullBytes, int hullVertCount);

    [JSImport("joltBodyDestroy", ModuleName)]
    private static partial void JoltBodyDestroy(int world, int bodyHandle);

    [JSImport("joltBodySetPose", ModuleName)]
    private static partial void JoltBodySetPose(int world, int bodyHandle, float px, float py, float pz, float qx, float qy, float qz, float qw, int activate);

    [JSImport("joltBodySetVelocity", ModuleName)]
    private static partial void JoltBodySetVelocity(int world, int bodyHandle, float lx, float ly, float lz, float ax, float ay, float az, int activate);

    [JSImport("joltBodyMoveKinematic", ModuleName)]
    private static partial void JoltBodyMoveKinematic(int world, int bodyHandle, float px, float py, float pz, float qx, float qy, float qz, float qw, float dt);

    [JSImport("joltBodyAddForce", ModuleName)]
    private static partial void JoltBodyAddForce(int world, int bodyHandle, float fx, float fy, float fz, float tx, float ty, float tz);

    [JSImport("joltBodyAddImpulse", ModuleName)]
    private static partial void JoltBodyAddImpulse(int world, int bodyHandle, float lx, float ly, float lz, float ax, float ay, float az);

    [JSImport("joltBodySetDynamicProps", ModuleName)]
    private static partial void JoltBodySetDynamicProps(int world, int bodyHandle, [JSMarshalAs<JSType.MemoryView>] Span<byte> propsBytes);

    [JSImport("joltBodyGetInfo", ModuleName)]
    private static partial int JoltBodyGetInfo(int world, int bodyHandle, [JSMarshalAs<JSType.MemoryView>] Span<byte> outStateBytes);

    [JSImport("joltJointCreate", ModuleName)]
    private static partial int JoltJointCreate(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> descBytes);

    [JSImport("joltJointUpdateMotor", ModuleName)]
    private static partial int JoltJointUpdateMotor(int world, int jointHandle, float target, float maxForce, int positionMode);

    [JSImport("joltJointDestroy", ModuleName)]
    private static partial void JoltJointDestroy(int world, int jointHandle);

    [JSImport("joltCharacterCreate", ModuleName)]
    private static partial int JoltCharacterCreate(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> descBytes, float px, float py, float pz);

    [JSImport("joltCharacterDestroy", ModuleName)]
    private static partial void JoltCharacterDestroy(int world, int charHandle);

    [JSImport("joltCharacterPrepare", ModuleName)]
    private static partial void JoltCharacterPrepare(int world, int charHandle, [JSMarshalAs<JSType.MemoryView>] Span<byte> inputBytes);

    [JSImport("joltWorldStep", ModuleName)]
    private static partial void JoltWorldStep(int world, float dt, int collisionSteps);

    [JSImport("joltWorldCapture", ModuleName)]
    private static partial int JoltWorldCapture(int world, int image);

    [JSImport("joltWorldGoBack", ModuleName)]
    private static partial int JoltWorldGoBack(int world, int image);

    [JSImport("joltWorldDropImage", ModuleName)]
    private static partial void JoltWorldDropImage(int world, int image);

    [JSImport("joltWorldCopyActiveStates", ModuleName)]
    private static partial int JoltWorldCopyActiveStates(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> outBytes, int capacity);

    [JSImport("joltWorldCopyAllStates", ModuleName)]
    private static partial int JoltWorldCopyAllStates(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> outBytes, int capacity);

    [JSImport("joltWorldCopyCharacterResults", ModuleName)]
    private static partial int JoltWorldCopyCharacterResults(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> outBytes, int capacity);

    [JSImport("joltWorldGetEventCounts", ModuleName)]
    private static partial void JoltWorldGetEventCounts(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> outCountsBytes);

    [JSImport("joltWorldDrainEvents", ModuleName)]
    private static partial void JoltWorldDrainEvents(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> outStartedBytes, int capStarted, [JSMarshalAs<JSType.MemoryView>] Span<byte> outEndedBytes, int capEnded);

    [JSImport("joltWorldGetStats", ModuleName)]
    private static partial int JoltWorldGetStats(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> outStatsBytes);

    [JSImport("joltQueryRaycast", ModuleName)]
    private static partial int JoltQueryRaycast(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> queryBytes, [JSMarshalAs<JSType.MemoryView>] Span<byte> excludeBytes, int excludeCount, [JSMarshalAs<JSType.MemoryView>] Span<byte> outHitsBytes, int capacity);

    [JSImport("joltQueryShapeCast", ModuleName)]
    private static partial int JoltQueryShapeCast(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> queryBytes, [JSMarshalAs<JSType.MemoryView>] Span<byte> hullBytes, int hullVertCount, [JSMarshalAs<JSType.MemoryView>] Span<byte> excludeBytes, int excludeCount, [JSMarshalAs<JSType.MemoryView>] Span<byte> outHitBytes);

    [JSImport("joltQueryOverlapShape", ModuleName)]
    private static partial int JoltQueryOverlapShape(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> queryBytes, [JSMarshalAs<JSType.MemoryView>] Span<byte> hullBytes, int hullVertCount, [JSMarshalAs<JSType.MemoryView>] Span<byte> excludeBytes, int excludeCount, [JSMarshalAs<JSType.MemoryView>] Span<byte> outEntitiesBytes, int capacity);

    [JSImport("joltQueryOverlapPoint", ModuleName)]
    private static partial int JoltQueryOverlapPoint(int world, float px, float py, float pz, int isPlanar, int mask, int includeSensors, [JSMarshalAs<JSType.MemoryView>] Span<byte> excludeBytes, int excludeCount, [JSMarshalAs<JSType.MemoryView>] Span<byte> outEntitiesBytes, int capacity);

    [JSImport("joltQueryRaycastBatch", ModuleName)]
    private static partial int JoltQueryRaycastBatch(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> reqsBytes, int count, [JSMarshalAs<JSType.MemoryView>] Span<byte> outHitsBytes, [JSMarshalAs<JSType.MemoryView>] Span<byte> outFlagsBytes);

    [JSImport("joltQueryShapeCastBatch", ModuleName)]
    private static partial int JoltQueryShapeCastBatch(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> reqsBytes, int count, [JSMarshalAs<JSType.MemoryView>] Span<byte> outHitsBytes, [JSMarshalAs<JSType.MemoryView>] Span<byte> outFlagsBytes);

    [JSImport("joltQueryOverlapShapeBatch", ModuleName)]
    private static partial int JoltQueryOverlapShapeBatch(int world, [JSMarshalAs<JSType.MemoryView>] Span<byte> reqsBytes, int count, [JSMarshalAs<JSType.MemoryView>] Span<byte> outEntitiesBytes, int entityCap, [JSMarshalAs<JSType.MemoryView>] Span<byte> outOffsetsBytes, [JSMarshalAs<JSType.MemoryView>] Span<byte> outCountsBytes);
}

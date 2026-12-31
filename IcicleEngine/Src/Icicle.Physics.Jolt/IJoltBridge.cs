namespace Icicle.Physics.Jolt;

/// <summary>Thin transport interface shared by the native and browser WebAssembly Jolt bridges.</summary>
public interface IJoltBridge
{
    uint Version();

    uint WorldCreate(
        uint maxBodies,
        uint maxBodyPairs,
        uint maxContactConstraints,
        int workerThreads,
        uint velocityIterations,
        uint positionIterations);
    void WorldDestroy(uint world);
    void WorldSetGravity(uint world, float gx, float gy, float gz);

    uint BodyCreate(uint world, in IjBodyDesc desc, ReadOnlySpan<float> hullVerts, uint hullVertCount);
    void BodyDestroy(uint world, uint bodyHandle);
    void BodySetPose(uint world, uint bodyHandle, float px, float py, float pz, float qx, float qy, float qz, float qw, uint activate);
    void BodySetVelocity(uint world, uint bodyHandle, float lx, float ly, float lz, float ax, float ay, float az, uint activate);
    void BodyMoveKinematic(uint world, uint bodyHandle, float px, float py, float pz, float qx, float qy, float qz, float qw, float dt);
    void BodyAddForce(uint world, uint bodyHandle, float fx, float fy, float fz, float tx, float ty, float tz);
    void BodyAddImpulse(uint world, uint bodyHandle, float lx, float ly, float lz, float ax, float ay, float az);
    void BodySetDynamicProps(uint world, uint bodyHandle, in IjDynamicProps props);
    bool BodyGetInfo(uint world, uint bodyHandle, out IjBodyState state);

    uint JointCreate(uint world, in IjJointDesc desc);
    bool JointUpdateMotor(uint world, uint jointHandle, float target, float maxForce, uint positionMode);
    void JointDestroy(uint world, uint jointHandle);

    uint CharacterCreate(uint world, in IjCharacterDesc desc, float px, float py, float pz);
    void CharacterDestroy(uint world, uint charHandle);
    void CharacterPrepare(uint world, uint charHandle, in IjCharacterInput input);

    void WorldStep(uint world, float dt, int collisionSteps);
    uint WorldCapture(uint world, uint image);
    bool WorldGoBack(uint world, uint image);
    void WorldDropImage(uint world, uint image);
    uint WorldCopyActiveStates(uint world, Span<IjBodyState> destination);
    uint WorldCopyAllStates(uint world, Span<IjBodyState> destination);
    uint WorldCopyCharacterResults(uint world, Span<IjCharacterResult> destination);
    void WorldGetEventCounts(uint world, out uint started, out uint ended);
    void WorldDrainEvents(uint world, Span<IjContactEvent> started, Span<IjContactEndEvent> ended);
    bool WorldGetStats(uint world, out IjWorldStats stats);

    uint QueryRaycast(uint world, in IjRayQuery query, ReadOnlySpan<ulong> excludeEntities, Span<IjQueryHit> hits);
    bool QueryShapeCast(uint world, in IjShapeCastQuery query, ReadOnlySpan<float> hullVerts, uint hullVertCount, ReadOnlySpan<ulong> excludeEntities, out IjQueryHit hit);
    uint QueryOverlapShape(uint world, in IjOverlapShapeQuery query, ReadOnlySpan<float> hullVerts, uint hullVertCount, ReadOnlySpan<ulong> excludeEntities, Span<ulong> entities);
    uint QueryOverlapPoint(uint world, float px, float py, float pz, uint isPlanar, uint mask, uint includeSensors, ReadOnlySpan<ulong> excludeEntities, Span<ulong> entities);
    uint QueryRaycastBatch(uint world, ReadOnlySpan<IjRaycastRequest> requests, Span<IjQueryHit> hits, Span<byte> hitFlags);
    uint QueryShapeCastBatch(uint world, ReadOnlySpan<IjShapeCastRequest> requests, Span<IjQueryHit> hits, Span<byte> hitFlags);
    uint QueryOverlapShapeBatch(uint world, ReadOnlySpan<IjOverlapShapeRequest> requests, Span<ulong> entities, Span<uint> offsets, Span<uint> counts);
}

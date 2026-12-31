#include <Jolt/Jolt.h>

#include <Jolt/Core/Factory.h>
#include <Jolt/Core/JobSystemSingleThreaded.h>
#if !defined(__wasm__)
#  include <Jolt/Core/JobSystemThreadPool.h>
#endif
#include <Jolt/Core/Memory.h>
#include <Jolt/Core/TempAllocator.h>
#include <Jolt/Physics/Body/BodyCreationSettings.h>
#include <Jolt/Physics/Body/BodyFilter.h>
#include <Jolt/Physics/Body/BodyInterface.h>
#include <Jolt/Physics/Body/BodyLockInterface.h>
#include <Jolt/Physics/Character/CharacterVirtual.h>
#include <Jolt/Physics/Collision/CastResult.h>
#include <Jolt/Physics/Collision/CollidePointResult.h>
#include <Jolt/Physics/Collision/CollideShape.h>
#include <Jolt/Physics/Collision/CollisionCollectorImpl.h>
#include <Jolt/Physics/Collision/CollisionDispatch.h>
#include <Jolt/Physics/Collision/CollisionGroup.h>
#include <Jolt/Physics/Collision/ContactListener.h>
#include <Jolt/Physics/Collision/GroupFilter.h>
#include <Jolt/Physics/Collision/PhysicsMaterialSimple.h>
#include <Jolt/Physics/Collision/RayCast.h>
#include <Jolt/Physics/Collision/Shape/BoxShape.h>
#include <Jolt/Physics/Collision/Shape/CapsuleShape.h>
#include <Jolt/Physics/Collision/Shape/ConvexHullShape.h>
#include <Jolt/Physics/Collision/Shape/ConvexShape.h>
#include <Jolt/Physics/Collision/Shape/CylinderShape.h>
#include <Jolt/Physics/Collision/Shape/HeightFieldShape.h>
#include <Jolt/Physics/Collision/Shape/RotatedTranslatedShape.h>
#include <Jolt/Physics/Collision/Shape/SphereShape.h>
#include <Jolt/Physics/Collision/ShapeCast.h>
#include <Jolt/Physics/Constraints/DistanceConstraint.h>
#include <Jolt/Physics/Constraints/FixedConstraint.h>
#include <Jolt/Physics/Constraints/HingeConstraint.h>
#include <Jolt/Physics/Constraints/PointConstraint.h>
#include <Jolt/Physics/Constraints/SliderConstraint.h>
#include <Jolt/Physics/Constraints/SwingTwistConstraint.h>
#include <Jolt/Physics/PhysicsSettings.h>
#include <Jolt/Physics/PhysicsSystem.h>
#include <Jolt/Physics/StateRecorder.h>

#include "IcicleJolt.h"

#include <algorithm>
#include <atomic>
#include <cfloat>
#include <cmath>
#include <cstddef>
#include <cstdlib>
#include <cstring>
#include <memory>
#if !defined(__wasm__)
#  include <mutex>
#  include <shared_mutex>
#endif
#include <unordered_map>
#include <vector>

// Cross-target ABI layout verification (identical on 64-bit native and 32-bit wasm32).
static_assert(sizeof(IjDynamicProps) == 40, "IjDynamicProps size mismatch");
static_assert(offsetof(IjDynamicProps, override_gravity) == 12, "IjDynamicProps.override_gravity");
static_assert(offsetof(IjDynamicProps, custom_gravity) == 16, "IjDynamicProps.custom_gravity");
static_assert(offsetof(IjDynamicProps, extra_accel) == 28, "IjDynamicProps.extra_accel");

static_assert(sizeof(IjBodyDesc) == 168, "IjBodyDesc size mismatch");
static_assert(offsetof(IjBodyDesc, entity_raw) == 0, "IjBodyDesc.entity_raw");
static_assert(offsetof(IjBodyDesc, kind) == 8, "IjBodyDesc.kind");
static_assert(offsetof(IjBodyDesc, layer_membership) == 24, "IjBodyDesc.layer_membership");
static_assert(offsetof(IjBodyDesc, mass) == 36, "IjBodyDesc.mass");
static_assert(offsetof(IjBodyDesc, position) == 52, "IjBodyDesc.position");
static_assert(offsetof(IjBodyDesc, rotation) == 64, "IjBodyDesc.rotation");
static_assert(offsetof(IjBodyDesc, half_extents) == 104, "IjBodyDesc.half_extents");
static_assert(offsetof(IjBodyDesc, dynamic) == 128, "IjBodyDesc.dynamic");

static_assert(sizeof(IjBodyState) == 80, "IjBodyState size mismatch");
static_assert(offsetof(IjBodyState, handle) == 8, "IjBodyState.handle");
static_assert(offsetof(IjBodyState, sleeping) == 20, "IjBodyState.sleeping");
static_assert(offsetof(IjBodyState, mass) == 24, "IjBodyState.mass");
static_assert(offsetof(IjBodyState, position) == 28, "IjBodyState.position");
static_assert(offsetof(IjBodyState, rotation) == 40, "IjBodyState.rotation");
static_assert(offsetof(IjBodyState, linear_velocity) == 56, "IjBodyState.linear_velocity");
static_assert(offsetof(IjBodyState, angular_velocity) == 68, "IjBodyState.angular_velocity");

static_assert(sizeof(IjJointDesc) == 128, "IjJointDesc size mismatch");
static_assert(offsetof(IjJointDesc, anchor_a) == 16, "IjJointDesc.anchor_a");
static_assert(offsetof(IjJointDesc, min_limit) == 64, "IjJointDesc.min_limit");
static_assert(offsetof(IjJointDesc, spring_damping) == 84, "IjJointDesc.spring_damping");
static_assert(offsetof(IjJointDesc, normal_a) == 88, "IjJointDesc.normal_a");
static_assert(offsetof(IjJointDesc, swing_bend) == 112, "IjJointDesc.swing_bend");
static_assert(offsetof(IjJointDesc, friction) == 120, "IjJointDesc.friction");

static_assert(sizeof(IjCharacterDesc) == 56, "IjCharacterDesc size mismatch");
static_assert(offsetof(IjCharacterDesc, radius) == 20, "IjCharacterDesc.radius");
static_assert(offsetof(IjCharacterDesc, gravity_scale) == 48, "IjCharacterDesc.gravity_scale");

static_assert(sizeof(IjCharacterInput) == 56, "IjCharacterInput size mismatch");
static_assert(offsetof(IjCharacterInput, flags) == 24, "IjCharacterInput.flags");
static_assert(offsetof(IjCharacterInput, gravity_scale) == 36, "IjCharacterInput.gravity_scale");
static_assert(offsetof(IjCharacterInput, extra_accel) == 40, "IjCharacterInput.extra_accel");
static_assert(offsetof(IjCharacterInput, drag) == 52, "IjCharacterInput.drag");

static_assert(sizeof(IjCharacterResult) == 64, "IjCharacterResult size mismatch");
static_assert(offsetof(IjCharacterResult, ground_state) == 12, "IjCharacterResult.ground_state");
static_assert(offsetof(IjCharacterResult, position) == 16, "IjCharacterResult.position");
static_assert(offsetof(IjCharacterResult, ground_velocity) == 52, "IjCharacterResult.ground_velocity");

static_assert(sizeof(IjContactEvent) == 64, "IjContactEvent size mismatch");
static_assert(offsetof(IjContactEvent, sensor_raw) == 16, "IjContactEvent.sensor_raw");
static_assert(offsetof(IjContactEvent, point) == 32, "IjContactEvent.point");
static_assert(offsetof(IjContactEvent, normal) == 44, "IjContactEvent.normal");
static_assert(offsetof(IjContactEvent, flags) == 56, "IjContactEvent.flags");

static_assert(sizeof(IjContactEndEvent) == 40, "IjContactEndEvent size mismatch");
static_assert(offsetof(IjContactEndEvent, flags) == 32, "IjContactEndEvent.flags");

static_assert(sizeof(IjWorldStats) == 40, "IjWorldStats size mismatch");
static_assert(offsetof(IjWorldStats, bodies) == 8, "IjWorldStats.bodies");
static_assert(offsetof(IjWorldStats, joints) == 36, "IjWorldStats.joints");

static_assert(sizeof(IjRayQuery) == 44, "IjRayQuery size mismatch");
static_assert(offsetof(IjRayQuery, nearest_only) == 36, "IjRayQuery.nearest_only");
static_assert(offsetof(IjRayQuery, exclude_sensors) == 40, "IjRayQuery.exclude_sensors");

static_assert(sizeof(IjShapeCastQuery) == 80, "IjShapeCastQuery size mismatch");
static_assert(offsetof(IjShapeCastQuery, direction) == 60, "IjShapeCastQuery.direction");
static_assert(offsetof(IjShapeCastQuery, max_distance) == 72, "IjShapeCastQuery.max_distance");
static_assert(offsetof(IjShapeCastQuery, exclude_sensors) == 76, "IjShapeCastQuery.exclude_sensors");

static_assert(sizeof(IjOverlapShapeQuery) == 64, "IjOverlapShapeQuery size mismatch");
static_assert(offsetof(IjOverlapShapeQuery, rotation) == 44, "IjOverlapShapeQuery.rotation");
static_assert(offsetof(IjOverlapShapeQuery, exclude_sensors) == 60, "IjOverlapShapeQuery.exclude_sensors");

static_assert(sizeof(IjQueryHit) == 40, "IjQueryHit size mismatch");
static_assert(offsetof(IjQueryHit, distance) == 8, "IjQueryHit.distance");
static_assert(offsetof(IjQueryHit, normal) == 24, "IjQueryHit.normal");

static_assert(sizeof(IjShapeDesc) == 24, "IjShapeDesc size mismatch");
static_assert(offsetof(IjShapeDesc, kind) == 0, "IjShapeDesc.kind");
static_assert(offsetof(IjShapeDesc, half_extents) == 4, "IjShapeDesc.half_extents");
static_assert(offsetof(IjShapeDesc, radius) == 16, "IjShapeDesc.radius");
static_assert(offsetof(IjShapeDesc, half_height) == 20, "IjShapeDesc.half_height");

static_assert(sizeof(IjRaycastRequest) == 36, "IjRaycastRequest size mismatch");
static_assert(offsetof(IjRaycastRequest, dir) == 12, "IjRaycastRequest.dir");
static_assert(offsetof(IjRaycastRequest, max_distance) == 24, "IjRaycastRequest.max_distance");
static_assert(offsetof(IjRaycastRequest, layer_mask) == 28, "IjRaycastRequest.layer_mask");
static_assert(offsetof(IjRaycastRequest, include_sensors) == 32, "IjRaycastRequest.include_sensors");
static_assert(offsetof(IjRaycastRequest, is_planar) == 33, "IjRaycastRequest.is_planar");

static_assert(sizeof(IjShapeCastRequest) == 76, "IjShapeCastRequest size mismatch");
static_assert(offsetof(IjShapeCastRequest, shape) == 0, "IjShapeCastRequest.shape");
static_assert(offsetof(IjShapeCastRequest, pos) == 24, "IjShapeCastRequest.pos");
static_assert(offsetof(IjShapeCastRequest, rot) == 36, "IjShapeCastRequest.rot");
static_assert(offsetof(IjShapeCastRequest, dir) == 52, "IjShapeCastRequest.dir");
static_assert(offsetof(IjShapeCastRequest, max_distance) == 64, "IjShapeCastRequest.max_distance");
static_assert(offsetof(IjShapeCastRequest, layer_mask) == 68, "IjShapeCastRequest.layer_mask");
static_assert(offsetof(IjShapeCastRequest, include_sensors) == 72, "IjShapeCastRequest.include_sensors");
static_assert(offsetof(IjShapeCastRequest, is_planar) == 73, "IjShapeCastRequest.is_planar");

static_assert(sizeof(IjOverlapShapeRequest) == 60, "IjOverlapShapeRequest size mismatch");
static_assert(offsetof(IjOverlapShapeRequest, shape) == 0, "IjOverlapShapeRequest.shape");
static_assert(offsetof(IjOverlapShapeRequest, pos) == 24, "IjOverlapShapeRequest.pos");
static_assert(offsetof(IjOverlapShapeRequest, rot) == 36, "IjOverlapShapeRequest.rot");
static_assert(offsetof(IjOverlapShapeRequest, layer_mask) == 52, "IjOverlapShapeRequest.layer_mask");
static_assert(offsetof(IjOverlapShapeRequest, include_sensors) == 56, "IjOverlapShapeRequest.include_sensors");
static_assert(offsetof(IjOverlapShapeRequest, is_planar) == 57, "IjOverlapShapeRequest.is_planar");

namespace {

using namespace JPH;

constexpr uint32_t kMaxPendingEvents = 65536u;

namespace Layers {
    constexpr ObjectLayer kNonMoving3D = 0;
    constexpr ObjectLayer kMoving3D    = 1;
    constexpr ObjectLayer kNonMoving2D = 2;
    constexpr ObjectLayer kMoving2D    = 3;
    constexpr uint        kCount       = 4;
}

namespace BpLayers {
    constexpr BroadPhaseLayer kNonMoving3D(0);
    constexpr BroadPhaseLayer kMoving3D(1);
    constexpr BroadPhaseLayer kNonMoving2D(2);
    constexpr BroadPhaseLayer kMoving2D(3);
    constexpr uint            kCount = 4;
}

#if !defined(__wasm__) && !defined(__EMSCRIPTEN__)
#  define IJ_THREAD_LOCAL thread_local
using OptionalMutex = std::mutex;
struct OptionalLock {
    std::lock_guard<std::mutex> guard;
    explicit OptionalLock(std::mutex& m) : guard(m) {}
};
using OptionalSharedMutex = std::shared_mutex;
struct OptionalUniqueLock {
    std::unique_lock<std::shared_mutex> guard;
    explicit OptionalUniqueLock(std::shared_mutex& m) : guard(m) {}
};
struct OptionalSharedLock {
    std::shared_lock<std::shared_mutex> guard;
    explicit OptionalSharedLock(std::shared_mutex& m) : guard(m) {}
};
#else
#  define IJ_THREAD_LOCAL static
struct OptionalMutex {};
struct OptionalLock {
    explicit OptionalLock(OptionalMutex&) {}
};
struct OptionalSharedMutex {};
struct OptionalUniqueLock {
    explicit OptionalUniqueLock(OptionalSharedMutex&) {}
};
struct OptionalSharedLock {
    explicit OptionalSharedLock(OptionalSharedMutex&) {}
};
#endif

// Tracked Jolt allocator so IjWorldStats.heap_bytes reports live solver memory.
std::atomic<uint64_t> g_jolt_heap_bytes{0};

void* JoltAlignedAlloc(size_t size, size_t alignment) {
    if (size == 0) size = 1;
    if (alignment < 16) alignment = 16;
    const size_t header = 2 * sizeof(size_t);
    void* raw = std::malloc(size + alignment + header);
    if (!raw) return nullptr;
    uintptr_t start = reinterpret_cast<uintptr_t>(raw) + header;
    uintptr_t aligned = (start + (alignment - 1)) & ~(alignment - 1);
    reinterpret_cast<void**>(aligned)[-2] = raw;
    reinterpret_cast<size_t*>(aligned)[-1] = size;
    g_jolt_heap_bytes.fetch_add(static_cast<uint64_t>(size), std::memory_order_relaxed);
    return reinterpret_cast<void*>(aligned);
}

void JoltFree(void* ptr) {
    if (!ptr) return;
    size_t size = reinterpret_cast<size_t*>(ptr)[-1];
    void* raw = reinterpret_cast<void**>(ptr)[-2];
    g_jolt_heap_bytes.fetch_sub(static_cast<uint64_t>(size), std::memory_order_relaxed);
    std::free(raw);
}

void* JoltAlloc(size_t size) {
    return JoltAlignedAlloc(size, 16);
}

void* JoltRealloc(void* ptr, size_t old_size, size_t new_size) {
    if (!ptr) return JoltAlloc(new_size);
    size_t stored_size = reinterpret_cast<size_t*>(ptr)[-1];
    size_t copy_size = std::min(old_size > 0 ? std::min(old_size, stored_size) : stored_size, new_size);
    void* next = JoltAlloc(new_size);
    if (!next) return nullptr;
    if (copy_size > 0) std::memcpy(next, ptr, copy_size);
    JoltFree(ptr);
    return next;
}

void NoopTrace(const char*, ...) {}

class BpLayerInterfaceImpl final : public BroadPhaseLayerInterface {
public:
    uint GetNumBroadPhaseLayers() const override { return BpLayers::kCount; }
    BroadPhaseLayer GetBroadPhaseLayer(ObjectLayer layer) const override {
        return BroadPhaseLayer(static_cast<BroadPhaseLayer::Type>(layer));
    }
#if defined(JPH_EXTERNAL_PROFILE) || defined(JPH_PROFILE_ENABLED)
    const char* GetBroadPhaseLayerName(BroadPhaseLayer layer) const override {
        switch (static_cast<BroadPhaseLayer::Type>(layer)) {
            case 0: return "NON_MOVING_3D";
            case 1: return "MOVING_3D";
            case 2: return "NON_MOVING_2D";
            case 3: return "MOVING_2D";
            default: return "UNKNOWN";
        }
    }
#endif
};

class ObjVsBpFilterImpl final : public ObjectVsBroadPhaseLayerFilter {
public:
    bool ShouldCollide(ObjectLayer obj, BroadPhaseLayer bp) const override {
        const auto b = static_cast<uint>(static_cast<BroadPhaseLayer::Type>(bp));
        switch (obj) {
            case Layers::kNonMoving3D: return b == 1;
            case Layers::kMoving3D:    return b == 0 || b == 1;
            case Layers::kNonMoving2D: return b == 3;
            case Layers::kMoving2D:    return b == 2 || b == 3;
            default:                   return false;
        }
    }
};

class ObjPairFilterImpl final : public ObjectLayerPairFilter {
public:
    bool ShouldCollide(ObjectLayer a, ObjectLayer b) const override {
        switch (a) {
            case Layers::kNonMoving3D: return b == Layers::kMoving3D;
            case Layers::kMoving3D:    return b == Layers::kNonMoving3D || b == Layers::kMoving3D;
            case Layers::kNonMoving2D: return b == Layers::kMoving2D;
            case Layers::kMoving2D:    return b == Layers::kNonMoving2D || b == Layers::kMoving2D;
            default:                   return false;
        }
    }
};

// Stores membership in GroupID and filter mask in SubGroupID for lock-free 32x32 bidirectional matching.
// Bodies without joints share one; a body with joints gets its own, which also knows the bodies it is joined with.
class BitmaskGroupFilter final : public GroupFilter {
public:
    BodyID              self;
    std::vector<BodyID> joined;  // once for each joint, so that a second joint still counts when the first goes

    bool CanCollide(const CollisionGroup& g1, const CollisionGroup& g2) const override {
        if ((g1.GetGroupID() & g2.GetSubGroupID()) == 0u || (g2.GetGroupID() & g1.GetSubGroupID()) == 0u) return false;
        if (joined.empty()) return true;
        const BodyID other = static_cast<const BitmaskGroupFilter*>(g2.GetGroupFilter())->self;
        return std::find(joined.begin(), joined.end(), other) == joined.end();
    }
};

class PlanarBpFilter final : public BroadPhaseLayerFilter {
    bool planar_;
public:
    explicit PlanarBpFilter(bool planar) : planar_(planar) {}
    bool ShouldCollide(BroadPhaseLayer layer) const override {
        const auto v = static_cast<uint>(static_cast<BroadPhaseLayer::Type>(layer));
        return planar_ ? (v == 2 || v == 3) : (v == 0 || v == 1);
    }
};

class PlanarObjFilter final : public ObjectLayerFilter {
    bool planar_;
public:
    explicit PlanarObjFilter(bool planar) : planar_(planar) {}
    bool ShouldCollide(ObjectLayer layer) const override {
        return planar_ ? (layer == Layers::kNonMoving2D || layer == Layers::kMoving2D)
                       : (layer == Layers::kNonMoving3D || layer == Layers::kMoving3D);
    }
};

class QueryBodyFilter final : public BodyFilter {
    uint32_t        mask_;
    const uint64_t* exclude_;
    uint32_t        exclude_count_;
    bool            include_sensors_;
public:
    QueryBodyFilter(uint32_t mask, const uint64_t* exclude, uint32_t exclude_count, bool include_sensors = true)
        : mask_(mask), exclude_(exclude), exclude_count_(exclude ? exclude_count : 0u), include_sensors_(include_sensors) {}
    bool ShouldCollideLocked(const Body& body) const override {
        if (!include_sensors_ && body.IsSensor()) return false;
        if ((body.GetCollisionGroup().GetGroupID() & mask_) == 0u) return false;
        const uint64_t ent = body.GetUserData();
        for (uint32_t i = 0; i < exclude_count_; ++i) {
            if (exclude_[i] == ent) return false;
        }
        return true;
    }
};

class CharacterBodyFilter final : public BodyFilter {
    uint64_t self_entity_;
    uint32_t membership_;
    uint32_t filter_;
public:
    CharacterBodyFilter(uint64_t self_entity, uint32_t membership, uint32_t filter)
        : self_entity_(self_entity), membership_(membership), filter_(filter) {}
    bool ShouldCollideLocked(const Body& body) const override {
        if (body.IsSensor()) return false;
        if (body.GetUserData() == self_entity_) return false;
        const CollisionGroup& cg = body.GetCollisionGroup();
        return ((membership_ & cg.GetSubGroupID()) != 0u) &&
               ((cg.GetGroupID() & filter_) != 0u);
    }
};

inline bool IsFinite3(const float v[3]) {
    return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
}

inline Quat SanitizeQuat(float qx, float qy, float qz, float qw, bool is_planar) {
    if (!std::isfinite(qx) || !std::isfinite(qy) || !std::isfinite(qz) || !std::isfinite(qw)) {
        return Quat::sIdentity();
    }
    if (is_planar) {
        const float len_sq = qz * qz + qw * qw;
        if (len_sq < 1e-12f) return Quat::sIdentity();
        const float inv = 1.0f / std::sqrt(len_sq);
        return Quat(0.0f, 0.0f, qz * inv, qw * inv);
    }
    const float len_sq = qx * qx + qy * qy + qz * qz + qw * qw;
    if (len_sq < 1e-12f) return Quat::sIdentity();
    const float inv = 1.0f / std::sqrt(len_sq);
    return Quat(qx * inv, qy * inv, qz * inv, qw * inv);
}

inline Vec3 SanitizeAxis(const float a[3], Vec3 fallback) {
    if (!IsFinite3(a)) return fallback;
    Vec3 v(a[0], a[1], a[2]);
    const float len_sq = v.LengthSq();
    if (len_sq < 1e-12f) return fallback;
    return v / std::sqrt(len_sq);
}

inline Vec3 OrthoAxis(Vec3 unit_axis) {
    Vec3 ref = (std::fabs(unit_axis.GetX()) < 0.9f) ? Vec3::sAxisX() : Vec3::sAxisY();
    return unit_axis.Cross(ref).Normalized();
}

inline int CompareFloatTotal(float left, float right) {
    int32_t a = 0, b = 0;
    std::memcpy(&a, &left, sizeof(a));
    std::memcpy(&b, &right, sizeof(b));
    a ^= (a >> 31) & 0x7FFFFFFF;
    b ^= (b >> 31) & 0x7FFFFFFF;
    return (a < b) ? -1 : (a > b ? 1 : 0);
}

inline bool HasValidPolygon2D(const float* xy, uint32_t count) {
    if (!xy || count < 3u || count > (UINT32_MAX / 2u)) return false;
    const size_t total = static_cast<size_t>(count) * 2u;
    for (size_t i = 0; i < total; ++i) {
        if (!std::isfinite(xy[i])) return false;
    }
    const float x0 = xy[0], y0 = xy[1];
    for (uint32_t i = 1; i < count; ++i) {
        const size_t ii = static_cast<size_t>(i) * 2u;
        const float ax = xy[ii] - x0;
        const float ay = xy[ii + 1u] - y0;
        for (uint32_t j = i + 1; j < count; ++j) {
            const size_t jj = static_cast<size_t>(j) * 2u;
            const float bx = xy[jj] - x0;
            const float by = xy[jj + 1u] - y0;
            if (std::fabs(ax * by - ay * bx) > 1e-6f) return true;
        }
    }
    return false;
}

inline bool HasValidHull3D(const float* xyz, uint32_t count) {
    if (!xyz || count < 4u || count > (UINT32_MAX / 3u)) return false;
    const size_t total = static_cast<size_t>(count) * 3u;
    for (size_t i = 0; i < total; ++i) {
        if (!std::isfinite(xyz[i])) return false;
    }
    const Vec3 p0(xyz[0], xyz[1], xyz[2]);
    for (uint32_t i = 1; i < count; ++i) {
        const size_t ii = static_cast<size_t>(i) * 3u;
        const Vec3 a = Vec3(xyz[ii], xyz[ii + 1u], xyz[ii + 2u]) - p0;
        for (uint32_t j = i + 1; j < count; ++j) {
            const size_t jj = static_cast<size_t>(j) * 3u;
            const Vec3 b = Vec3(xyz[jj], xyz[jj + 1u], xyz[jj + 2u]) - p0;
            const Vec3 cross = a.Cross(b);
            if (cross.LengthSq() < 1e-10f) continue;
            for (uint32_t k = j + 1; k < count; ++k) {
                const size_t kk = static_cast<size_t>(k) * 3u;
                const Vec3 c = Vec3(xyz[kk], xyz[kk + 1u], xyz[kk + 2u]) - p0;
                if (std::fabs(cross.Dot(c)) > 1e-7f) return true;
            }
        }
    }
    return false;
}

RefConst<Shape> BuildConvexHullShape(const Array<Vec3>& pts, float density) {
    Vec3 lo = pts[0], hi = pts[0];
    for (const Vec3& p : pts) {
        lo = Vec3::sMin(lo, p);
        hi = Vec3::sMax(hi, p);
    }
    const Vec3 half = (hi - lo) * 0.5f;
    const float min_half = std::min({half.GetX(), half.GetY(), half.GetZ()});
    const float radius = std::min(cDefaultConvexRadius, std::max(0.0f, min_half * 0.25f));

    Ref<ConvexHullShapeSettings> s = new ConvexHullShapeSettings(pts, radius);
    s->SetDensity(density);
    Shape::ShapeResult res = s->Create();
    if (res.IsValid()) return res.Get();

    if (radius > 0.0f) {
        Ref<ConvexHullShapeSettings> s0 = new ConvexHullShapeSettings(pts, 0.0f);
        s0->SetDensity(density);
        res = s0->Create();
        if (res.IsValid()) return res.Get();
    }
    return nullptr;
}

RefConst<Shape> BuildHeightField(const float* heights, uint32_t count) {
    const uint32_t side = static_cast<uint32_t>(std::lround(std::sqrt(static_cast<double>(count))));
    if (heights == nullptr || side < 4u || side * side != count) return nullptr;
    for (uint32_t i = 0; i < count; ++i) {
        if (!std::isfinite(heights[i])) return nullptr;
    }
    const float half = 0.5f * static_cast<float>(side - 1u);
    Ref<HeightFieldShapeSettings> field = new HeightFieldShapeSettings(heights, Vec3(-half, 0.0f, -half), Vec3::sOne(), side);
    field->mBlockSize = 4;
    field->mBitsPerSample = 16;
    auto res = field->Create();
    return res.IsValid() ? res.Get() : nullptr;
}

RefConst<Shape> BuildShape(
    uint32_t     shape_kind,
    bool         is_planar,
    const float  half_extents[3],
    float        radius,
    float        half_height,
    float        density,
    const float* hull_verts,
    uint32_t     hull_vert_count)
{
    const float d = (std::isfinite(density) && density > 0.0f) ? density : 1000.0f;
    if (is_planar) {
        switch (shape_kind) {
            case IJ_SHAPE2D_CIRCLE: {
                if (!std::isfinite(radius)) return nullptr;
                const float r = std::max(radius, IJ_MIN_SHAPE_DIM);
                const float cr = std::min(cDefaultConvexRadius, std::min(r, IJ_PLANAR_HALF_DEPTH) * 0.5f);
                Ref<CylinderShapeSettings> cyl = new CylinderShapeSettings(IJ_PLANAR_HALF_DEPTH, r, cr);
                cyl->SetDensity(d);
                const Quat rot_x90 = Quat::sRotation(Vec3::sAxisX(), 0.5f * JPH_PI);
                Ref<RotatedTranslatedShapeSettings> rt = new RotatedTranslatedShapeSettings(Vec3::sZero(), rot_x90, cyl);
                auto res = rt->Create();
                return res.IsValid() ? res.Get() : nullptr;
            }
            case IJ_SHAPE2D_BOX: {
                if (!std::isfinite(half_extents[0]) || !std::isfinite(half_extents[1])) return nullptr;
                const float hx = std::max(half_extents[0], IJ_MIN_SHAPE_DIM);
                const float hy = std::max(half_extents[1], IJ_MIN_SHAPE_DIM);
                const float hz = IJ_PLANAR_HALF_DEPTH;
                const float cr = std::min(cDefaultConvexRadius, std::min({hx, hy, hz}) * 0.5f);
                Ref<BoxShapeSettings> box = new BoxShapeSettings(Vec3(hx, hy, hz), cr);
                box->SetDensity(d);
                auto res = box->Create();
                return res.IsValid() ? res.Get() : nullptr;
            }
            case IJ_SHAPE2D_CAPSULE: {
                if (!std::isfinite(radius) || !std::isfinite(half_height)) return nullptr;
                const float r = std::max(radius, IJ_MIN_SHAPE_DIM);
                const float hh = std::max(half_height, IJ_MIN_SHAPE_DIM);
                Ref<CapsuleShapeSettings> cap = new CapsuleShapeSettings(hh, r);
                cap->SetDensity(d);
                auto res = cap->Create();
                return res.IsValid() ? res.Get() : nullptr;
            }
            case IJ_SHAPE2D_POLYGON: {
                if (!HasValidPolygon2D(hull_verts, hull_vert_count)) return nullptr;
                Array<Vec3> pts;
                pts.reserve(static_cast<size_t>(hull_vert_count) * 2u);
                for (uint32_t i = 0; i < hull_vert_count; ++i) {
                    const size_t ii = static_cast<size_t>(i) * 2u;
                    const float x = hull_verts[ii];
                    const float y = hull_verts[ii + 1u];
                    pts.emplace_back(x, y, -IJ_PLANAR_HALF_DEPTH);
                    pts.emplace_back(x, y, +IJ_PLANAR_HALF_DEPTH);
                }
                return BuildConvexHullShape(pts, d);
            }
            default:
                return nullptr;
        }
    }

    switch (shape_kind) {
        case IJ_SHAPE3D_BOX: {
            if (!IsFinite3(half_extents)) return nullptr;
            const float hx = std::max(half_extents[0], IJ_MIN_SHAPE_DIM);
            const float hy = std::max(half_extents[1], IJ_MIN_SHAPE_DIM);
            const float hz = std::max(half_extents[2], IJ_MIN_SHAPE_DIM);
            const float cr = std::min(cDefaultConvexRadius, std::min({hx, hy, hz}) * 0.5f);
            Ref<BoxShapeSettings> box = new BoxShapeSettings(Vec3(hx, hy, hz), cr);
            box->SetDensity(d);
            auto res = box->Create();
            return res.IsValid() ? res.Get() : nullptr;
        }
        case IJ_SHAPE3D_SPHERE: {
            if (!std::isfinite(radius)) return nullptr;
            const float r = std::max(radius, IJ_MIN_SHAPE_DIM);
            Ref<SphereShapeSettings> sph = new SphereShapeSettings(r);
            sph->SetDensity(d);
            auto res = sph->Create();
            return res.IsValid() ? res.Get() : nullptr;
        }
        case IJ_SHAPE3D_CAPSULE: {
            if (!std::isfinite(radius) || !std::isfinite(half_height)) return nullptr;
            const float r = std::max(radius, IJ_MIN_SHAPE_DIM);
            const float hh = std::max(half_height, IJ_MIN_SHAPE_DIM);
            Ref<CapsuleShapeSettings> cap = new CapsuleShapeSettings(hh, r);
            cap->SetDensity(d);
            auto res = cap->Create();
            return res.IsValid() ? res.Get() : nullptr;
        }
        case IJ_SHAPE3D_CYLINDER: {
            if (!std::isfinite(radius) || !std::isfinite(half_height)) return nullptr;
            const float r = std::max(radius, IJ_MIN_SHAPE_DIM);
            const float hh = std::max(half_height, IJ_MIN_SHAPE_DIM);
            const float cr = std::min(cDefaultConvexRadius, std::min(r, hh) * 0.5f);
            Ref<CylinderShapeSettings> cyl = new CylinderShapeSettings(hh, r, cr);
            cyl->SetDensity(d);
            auto res = cyl->Create();
            return res.IsValid() ? res.Get() : nullptr;
        }
        case IJ_SHAPE3D_CONVEX_HULL: {
            if (!HasValidHull3D(hull_verts, hull_vert_count)) return nullptr;
            Array<Vec3> pts;
            pts.reserve(hull_vert_count);
            for (uint32_t i = 0; i < hull_vert_count; ++i) {
                pts.emplace_back(hull_verts[i * 3], hull_verts[i * 3 + 1], hull_verts[i * 3 + 2]);
            }
            return BuildConvexHullShape(pts, d);
        }
        default:
            return nullptr;
    }
}

struct BodyRecord {
    bool           alive = false;
    BodyID         body_id;  // of the last body here when it is not alive
    std::shared_ptr<Body> body;
    uint64_t       entity_raw = 0;
    uint32_t       handle = IJ_INVALID_HANDLE;
    uint32_t       kind = IJ_BODY_STATIC;
    bool           is_planar = false;
    uint32_t       collider_flags = 0;
    float          mass = 0.0f;
    IjDynamicProps dyn{};
    bool           was_active = false;
    bool           dirty = false;
    bool           report_this_step = false;
    Ref<BitmaskGroupFilter> own_filter;  // null until the body has a joint
};

struct JointRecord {
    bool                   alive = false;
    uint32_t               kind = IJ_JOINT_FIXED;
    bool                   fixed_to_world = false;
    bool                   parts_bodies = false;  // the joined bodies do not collide with each other
    uint32_t               body_a_handle = IJ_INVALID_HANDLE;
    uint32_t               body_b_handle = IJ_INVALID_HANDLE;
    float                  spring_frequency = 0.0f;
    float                  spring_damping = 0.0f;
    float                  limit_offset = 0.0f;
    Ref<TwoBodyConstraint> constraint;
};

// e to the power of x, for x up to 0. Every C library rounds std::exp in its own way; this is SimMath.Exp of Icicle.Core.
float ExpDown(float x) {
    if (!(x >= -700.0f)) return 0.0f;
    const double doublings = std::nearbyint(x * 1.4426950408889634);
    const double r = x - doublings * 0.6931471804855391 - doublings * 7.440617110012397e-11;
    const double r2 = r * r;
    const double tail = 0.5000000000000012 + 0.166666666666667 * r + r2 * (0.04166666666651543 + 0.008333333333307184 * r)
        + r2 * r2 * (0.0013888888947013055 + 0.0001984126991744855 * r + r2 * (2.480148994461855e-05 + 2.755721623292611e-06 * r)
            + r2 * r2 * (2.763127965730281e-07 + 2.5117884004799374e-08 * r));
    return static_cast<float>(std::ldexp(1.0 + (r + r2 * tail), static_cast<int>(doublings)));
}

struct CharacterRecord {
    bool                  alive = false;
    uint32_t              char_id = 0;
    uint64_t              entity_raw = 0;
    bool                  is_planar = false;
    uint32_t              layer_membership = 1u;
    uint32_t              layer_filter = IJ_ALL_LAYERS;
    float                 default_step_up = 0.4f;
    float                 default_stick_down = 0.5f;
    float                 default_gravity_scale = 1.0f;
    bool                  has_input = false;
    IjCharacterInput      input{};
    Vec3                  volume_vel = Vec3::sZero();  // horizontal velocity accumulated from extra_accel
    Ref<CharacterVirtual> character;
};

inline uint64_t PackBodyPair(BodyID a, BodyID b) {
    uint32_t x = a.GetIndexAndSequenceNumber();
    uint32_t y = b.GetIndexAndSequenceNumber();
    if (x > y) std::swap(x, y);
    return (static_cast<uint64_t>(x) << 32) | static_cast<uint64_t>(y);
}

struct ActiveContactInfo {
    BodyID   body1_id;
    BodyID   body2_id;
    uint64_t a_raw;
    uint64_t b_raw;
    uint64_t sensor_raw;
    uint64_t other_raw;
    uint32_t flags;
    bool     in_jolt;
    bool     touched_this_step;
};

struct RawContactOp {
    enum Kind : uint8_t { Added = 0, Persisted = 1, Removed = 2 };
    Kind           kind;
    uint64_t       pair_key;
    BodyID         b1;
    BodyID         b2;
    IjContactEvent ev;
};

// All that this file remembers of a world from one step to the next. An image has a copy of it.
struct WorldState {
    Vec3     gravity{0.0f, -9.81f, 0.0f};

    std::vector<BodyRecord>      bodies;       // 1-based handles (index = handle - 1), at the index of their BodyID
    std::vector<uint32_t>        free_bodies;
    uint32_t                     live_body_count = 0;

    std::vector<JointRecord>     joints;
    std::vector<uint32_t>        free_joints;
    uint32_t                     live_joint_count = 0;

    std::vector<CharacterRecord> characters;
    std::vector<uint32_t>        free_characters;
    uint32_t                     live_char_count = 0;
    uint32_t                     next_char_id = 1;

    std::vector<uint32_t>        prev_active_handles;
    std::vector<uint32_t>        dirty_handles;
    std::vector<uint32_t>        step_report_handles;

    std::unordered_map<uint64_t, ActiveContactInfo> active_contacts;
    std::vector<IjContactEvent>    pending_started;
    std::vector<IjContactEndEvent> pending_ended;
    uint32_t                       dropped_events = 0;

    uint32_t bodies_added_since_opt = 0;
    uint64_t step_count = 0;
};

class StateBytes final : public StateRecorder {
    std::vector<uint8_t> bytes_;
    size_t               written_ = 0;
    size_t               read_ = 0;
public:
    void Clear() { written_ = 0; }
    void Rewind() { read_ = 0; }
    // Jolt writes a few bytes at a time, tens of thousands of times for a heap of bodies.
    void WriteBytes(const void* data, size_t count) override {
        if (written_ + count > bytes_.size()) bytes_.resize(std::max(bytes_.size() * 2, written_ + count));
        std::memcpy(bytes_.data() + written_, data, count);
        written_ += count;
    }
    void ReadBytes(void* data, size_t count) override {
        std::memcpy(data, bytes_.data() + read_, count);
        read_ += count;
    }
    bool IsEOF() const override { return read_ >= written_; }
    bool IsFailed() const override { return false; }
};

// A world between two steps. Bodies, constraints and characters that are removed live on in it, and come back with their numbers.
struct WorldImage {
    WorldState   state;
    Constraints  constraints;  // in the order Jolt solves them
    StateBytes   motion;
};

struct WorldContext;

class WorldContactListener final : public ContactListener {
    WorldContext* world_;
public:
    explicit WorldContactListener(WorldContext* w) : world_(w) {}
    void OnContactAdded(const Body& b1, const Body& b2, const ContactManifold& manifold, ContactSettings& settings) override;
    void OnContactPersisted(const Body& b1, const Body& b2, const ContactManifold& manifold, ContactSettings& settings) override;
    void OnContactRemoved(const SubShapeIDPair& pair) override;
};

struct WorldContext : WorldState {
    BpLayerInterfaceImpl                    bp_iface;
    ObjVsBpFilterImpl                       obj_vs_bp;
    ObjPairFilterImpl                       obj_pair;
    Ref<BitmaskGroupFilter>                 group_filter;
    std::unique_ptr<TempAllocator>          temp_alloc;
    std::unique_ptr<JobSystem>              job_system;
    std::unique_ptr<WorldContactListener>   contact_listener;
    PhysicsSystem                           system;

    bool     is_multithread = false;
    uint32_t worker_threads = 0;
    uint32_t max_bodies = 0;
    uint32_t nodes_since_step = 0;  // that going back took for the trees of the broad phase

    /// Jolt ends the process when those trees run out of nodes, of which it has more than one for each body. A body that leaves gives none
    /// back before the trees are made anew, which a step does.
    void SpareNodes() {
        // Bodies that are added one by one take a node for every three.
        if (nodes_since_step + bodies_added_since_opt / 3u <= max_bodies / 4u) return;
        system.OptimizeBroadPhase();
        nodes_since_step = 0;
        bodies_added_since_opt = 0;
    }

    BodyIDVector                 jolt_active_ids;
    OptionalMutex                contact_mutex;
    std::vector<RawContactOp>    step_ops;

    std::vector<std::unique_ptr<WorldImage>> images;  // 1-based handles (index = handle - 1)

    BodyRecord* GetBody(uint32_t handle) {
        if (handle == 0 || handle == IJ_INVALID_HANDLE || handle > bodies.size()) return nullptr;
        BodyRecord& rec = bodies[handle - 1];
        return rec.alive ? &rec : nullptr;
    }

    const BodyRecord* GetBodyByJoltID(BodyID id) const {
        const uint32_t idx = id.GetIndex();
        if (idx >= bodies.size()) return nullptr;
        const BodyRecord& rec = bodies[idx];
        return (rec.alive && rec.body_id == id) ? &rec : nullptr;
    }

    JointRecord* GetJoint(uint32_t handle) {
        if (handle == 0 || handle == IJ_INVALID_HANDLE || handle > joints.size()) return nullptr;
        JointRecord& rec = joints[handle - 1];
        return rec.alive ? &rec : nullptr;
    }

    CharacterRecord* GetCharacter(uint32_t handle) {
        if (handle == 0 || handle == IJ_INVALID_HANDLE || handle > characters.size()) return nullptr;
        CharacterRecord& rec = characters[handle - 1];
        return rec.alive ? &rec : nullptr;
    }

    void MarkDirty(BodyRecord& rec) {
        if (!rec.dirty) {
            rec.dirty = true;
            dirty_handles.push_back(rec.handle);
        }
    }

    ~WorldContext() {
        for (auto& j : joints) {
            if (j.alive && j.constraint != nullptr) {
                system.RemoveConstraint(j.constraint.GetPtr());
            }
        }
        BodyInterface& bi = system.GetBodyInterfaceNoLock();
        for (auto& b : bodies) {
            if (b.alive) {
                bi.RemoveBody(b.body_id);
                bi.UnassignBodyID(b.body_id);
            }
        }
        // The system frees the bodies, so none may outlive it.
        images.clear();
        static_cast<WorldState&>(*this) = {};
        system.SetContactListener(nullptr);
    }

    void PushStarted(const IjContactEvent& ev) {
        if (pending_started.size() < kMaxPendingEvents) {
            pending_started.push_back(ev);
        } else {
            ++dropped_events;
        }
    }

    void PushEnded(const ActiveContactInfo& info) {
        if (pending_ended.size() < kMaxPendingEvents) {
            IjContactEndEvent e{};
            e.a_raw = info.a_raw;
            e.b_raw = info.b_raw;
            e.sensor_raw = info.sensor_raw;
            e.other_raw = info.other_raw;
            e.flags = info.flags;
            pending_ended.push_back(e);
        } else {
            ++dropped_events;
        }
    }
};

bool BuildCanonicalContact(
    const WorldContext&    world,
    const Body&            b1,
    const Body&            b2,
    const ContactManifold& manifold,
    IjContactEvent&        out_ev)
{
    const BodyRecord* r1 = world.GetBodyByJoltID(b1.GetID());
    const BodyRecord* r2 = world.GetBodyByJoltID(b2.GetID());
    if (!r1 || !r2) return false;
    const uint32_t combined = r1->collider_flags | r2->collider_flags;
    if ((combined & (IJ_COLLIDER_FLAG_SENSOR | IJ_COLLIDER_FLAG_EVENTS)) == 0u) return false;

    const bool swap = r1->entity_raw > r2->entity_raw;
    const BodyRecord* ra = swap ? r2 : r1;
    const BodyRecord* rb = swap ? r1 : r2;

    out_ev = {};
    out_ev.a_raw = ra->entity_raw;
    out_ev.b_raw = rb->entity_raw;
    out_ev.flags = combined;

    const bool a_sensor = (ra->collider_flags & IJ_COLLIDER_FLAG_SENSOR) != 0u;
    const bool b_sensor = (rb->collider_flags & IJ_COLLIDER_FLAG_SENSOR) != 0u;
    if (a_sensor) {
        out_ev.sensor_raw = ra->entity_raw;
        out_ev.other_raw = rb->entity_raw;
    } else if (b_sensor) {
        out_ev.sensor_raw = rb->entity_raw;
        out_ev.other_raw = ra->entity_raw;
    }

    RVec3 pt = manifold.mBaseOffset;
    if (!manifold.mRelativeContactPointsOn1.empty()) {
        pt = (manifold.GetWorldSpaceContactPointOn1(0) + manifold.GetWorldSpaceContactPointOn2(0)) * 0.5f;
    }
    // Jolt mWorldSpaceNormal points from body1 to body2 (shortest push direction for body2).
    Vec3 n = swap ? -manifold.mWorldSpaceNormal : manifold.mWorldSpaceNormal;
    if (ra->is_planar || rb->is_planar) {
        pt.SetZ(0.0f);
        n.SetZ(0.0f);
    }
    const float n_len_sq = n.LengthSq();
    if (n_len_sq > 1e-12f) n /= std::sqrt(n_len_sq);

    out_ev.point[0] = static_cast<float>(pt.GetX());
    out_ev.point[1] = static_cast<float>(pt.GetY());
    out_ev.point[2] = static_cast<float>(pt.GetZ());
    out_ev.normal[0] = n.GetX();
    out_ev.normal[1] = n.GetY();
    out_ev.normal[2] = n.GetZ();
    return true;
}

void WorldContactListener::OnContactAdded(
    const Body& b1, const Body& b2, const ContactManifold& manifold, ContactSettings&)
{
    IjContactEvent ev{};
    if (!BuildCanonicalContact(*world_, b1, b2, manifold, ev)) return;
    OptionalLock lock(world_->contact_mutex);
    world_->step_ops.push_back(RawContactOp{
        RawContactOp::Added, PackBodyPair(b1.GetID(), b2.GetID()), b1.GetID(), b2.GetID(), ev
    });
}

void WorldContactListener::OnContactPersisted(
    const Body& b1, const Body& b2, const ContactManifold& manifold, ContactSettings&)
{
    const BodyRecord* r1 = world_->GetBodyByJoltID(b1.GetID());
    const BodyRecord* r2 = world_->GetBodyByJoltID(b2.GetID());
    if (!r1 || !r2) return;
    const uint32_t combined = r1->collider_flags | r2->collider_flags;
    if ((combined & (IJ_COLLIDER_FLAG_SENSOR | IJ_COLLIDER_FLAG_EVENTS)) == 0u) return;
    OptionalLock lock(world_->contact_mutex);
    world_->step_ops.push_back(RawContactOp{
        RawContactOp::Persisted, PackBodyPair(b1.GetID(), b2.GetID()), b1.GetID(), b2.GetID(), {}
    });
}

void WorldContactListener::OnContactRemoved(const SubShapeIDPair& pair) {
    OptionalLock lock(world_->contact_mutex);
    world_->step_ops.push_back(RawContactOp{
        RawContactOp::Removed,
        PackBodyPair(pair.GetBody1ID(), pair.GetBody2ID()),
        pair.GetBody1ID(),
        pair.GetBody2ID(),
        {}
    });
}

void ProcessStepContacts(WorldContext& w) {
    const BodyInterface& bi = w.system.GetBodyInterfaceNoLock();
    for (auto& kv : w.active_contacts) {
        kv.second.touched_this_step = false;
    }

    // Reconcile contact ops after Update so IsActive() reflects post-step sleep without races.
    for (const RawContactOp& op : w.step_ops) {
        auto it = w.active_contacts.find(op.pair_key);
        if (op.kind == RawContactOp::Added) {
            if (it == w.active_contacts.end()) {
                ActiveContactInfo info{};
                info.body1_id = op.b1;
                info.body2_id = op.b2;
                info.a_raw = op.ev.a_raw;
                info.b_raw = op.ev.b_raw;
                info.sensor_raw = op.ev.sensor_raw;
                info.other_raw = op.ev.other_raw;
                info.flags = op.ev.flags;
                info.in_jolt = true;
                info.touched_this_step = true;
                w.active_contacts.emplace(op.pair_key, info);
                w.PushStarted(op.ev);
            } else {
                it->second.in_jolt = true;
                it->second.touched_this_step = true;
            }
        } else if (op.kind == RawContactOp::Persisted) {
            if (it != w.active_contacts.end()) {
                it->second.in_jolt = true;
                it->second.touched_this_step = true;
            }
        } else {
            if (it == w.active_contacts.end()) continue;
            const bool alive1 = w.GetBodyByJoltID(it->second.body1_id) != nullptr;
            const bool alive2 = w.GetBodyByJoltID(it->second.body2_id) != nullptr;
            if (alive1 && alive2 && !bi.IsActive(it->second.body1_id) && !bi.IsActive(it->second.body2_id)) {
                // Jolt drops contact callbacks when resting bodies go to sleep; preserve active pair.
                it->second.in_jolt = false;
            } else {
                w.PushEnded(it->second);
                w.active_contacts.erase(it);
            }
        }
    }
    w.step_ops.clear();

    // If a sleeping contact pair woke up (e.g. teleported away) and did not re-contact, end it.
    for (auto it = w.active_contacts.begin(); it != w.active_contacts.end(); ) {
        if (!it->second.in_jolt && !it->second.touched_this_step) {
            const bool alive1 = w.GetBodyByJoltID(it->second.body1_id) != nullptr;
            const bool alive2 = w.GetBodyByJoltID(it->second.body2_id) != nullptr;
            if (!alive1 || !alive2 || bi.IsActive(it->second.body1_id) || bi.IsActive(it->second.body2_id)) {
                w.PushEnded(it->second);
                it = w.active_contacts.erase(it);
                continue;
            }
        }
        ++it;
    }
}

void FillBodyState(const WorldContext& w, const BodyRecord& rec, IjBodyState& out) {
    const BodyInterface& bi = w.system.GetBodyInterfaceNoLock();
    RVec3 pos = RVec3::sZero();
    Quat rot = Quat::sIdentity();
    bi.GetPositionAndRotation(rec.body_id, pos, rot);
    Vec3 lin = Vec3::sZero();
    Vec3 ang = Vec3::sZero();
    if (rec.kind != IJ_BODY_STATIC) {
        bi.GetLinearAndAngularVelocity(rec.body_id, lin, ang);
    }

    out.entity_raw = rec.entity_raw;
    out.handle = rec.handle;
    out.is_planar = rec.is_planar ? 1u : 0u;
    out.kind = rec.kind;
    out.sleeping = (rec.kind == IJ_BODY_STATIC || !bi.IsActive(rec.body_id)) ? 1u : 0u;
    out.mass = rec.mass;

    if (rec.is_planar) {
        rot = SanitizeQuat(0.0f, 0.0f, rot.GetZ(), rot.GetW(), true);
        out.position[0] = static_cast<float>(pos.GetX());
        out.position[1] = static_cast<float>(pos.GetY());
        out.position[2] = 0.0f;
        out.rotation[0] = 0.0f;
        out.rotation[1] = 0.0f;
        out.rotation[2] = rot.GetZ();
        out.rotation[3] = rot.GetW();
        out.linear_velocity[0] = lin.GetX();
        out.linear_velocity[1] = lin.GetY();
        out.linear_velocity[2] = 0.0f;
        out.angular_velocity[0] = 0.0f;
        out.angular_velocity[1] = 0.0f;
        out.angular_velocity[2] = ang.GetZ();
    } else {
        out.position[0] = static_cast<float>(pos.GetX());
        out.position[1] = static_cast<float>(pos.GetY());
        out.position[2] = static_cast<float>(pos.GetZ());
        out.rotation[0] = rot.GetX();
        out.rotation[1] = rot.GetY();
        out.rotation[2] = rot.GetZ();
        out.rotation[3] = rot.GetW();
        out.linear_velocity[0] = lin.GetX();
        out.linear_velocity[1] = lin.GetY();
        out.linear_velocity[2] = lin.GetZ();
        out.angular_velocity[0] = ang.GetX();
        out.angular_velocity[1] = ang.GetY();
        out.angular_velocity[2] = ang.GetZ();
    }
}

void ApplyHingeMotor(
    HingeConstraint* hc,
    float            target,
    float            max_force,
    bool             position_mode,
    float            spring_freq,
    float            spring_damp,
    float            angle_offset)
{
    MotorSettings& ms = hc->GetMotorSettings();
    if (std::isfinite(max_force) && max_force > 0.0f) {
        ms.SetTorqueLimit(max_force);
        if (position_mode) {
            ms.mSpringSettings.mMode = ESpringMode::FrequencyAndDamping;
            ms.mSpringSettings.mFrequency = (std::isfinite(spring_freq) && spring_freq > 0.0f) ? spring_freq : 8.0f;
            ms.mSpringSettings.mDamping = spring_damp;
            hc->SetMotorState(EMotorState::Position);
            hc->SetTargetAngle(std::isfinite(target) ? (target - angle_offset) : 0.0f);
        } else {
            hc->SetMotorState(EMotorState::Velocity);
            hc->SetTargetAngularVelocity(std::isfinite(target) ? target : 0.0f);
        }
    } else {
        hc->SetMotorState(EMotorState::Off);
    }
}

void ApplySliderMotor(
    SliderConstraint* sc,
    float             target,
    float             max_force,
    bool              position_mode,
    float             spring_freq,
    float             spring_damp,
    float             pos_offset)
{
    MotorSettings& ms = sc->GetMotorSettings();
    if (std::isfinite(max_force) && max_force > 0.0f) {
        ms.SetForceLimit(max_force);
        if (position_mode) {
            ms.mSpringSettings.mMode = ESpringMode::FrequencyAndDamping;
            ms.mSpringSettings.mFrequency = (std::isfinite(spring_freq) && spring_freq > 0.0f) ? spring_freq : 8.0f;
            ms.mSpringSettings.mDamping = spring_damp;
            sc->SetMotorState(EMotorState::Position);
            sc->SetTargetPosition(std::isfinite(target) ? (target - pos_offset) : 0.0f);
        } else {
            sc->SetMotorState(EMotorState::Velocity);
            sc->SetTargetVelocity(std::isfinite(target) ? target : 0.0f);
        }
    } else {
        sc->SetMotorState(EMotorState::Off);
    }
}

inline uint32_t MapGroundState(CharacterBase::EGroundState gs) {
    switch (gs) {
        case CharacterBase::EGroundState::OnGround:      return IJ_GROUND_ON_GROUND;
        case CharacterBase::EGroundState::OnSteepGround: return IJ_GROUND_ON_STEEP_GROUND;
        case CharacterBase::EGroundState::NotSupported:  return IJ_GROUND_NOT_SUPPORTED;
        case CharacterBase::EGroundState::InAir:
        default:                                         return IJ_GROUND_IN_AIR;
    }
}

// Global Jolt initialization and world registry.
OptionalSharedMutex g_registry_mutex;
std::atomic<bool> g_jolt_initialized{false};
std::vector<std::shared_ptr<WorldContext>> g_worlds;
std::vector<uint32_t> g_free_worlds;

void EnsureJoltInitializedLocked() {
    if (g_jolt_initialized.load(std::memory_order_relaxed)) return;
    Allocate = JoltAlloc;
    Reallocate = JoltRealloc;
    Free = JoltFree;
    AlignedAllocate = JoltAlignedAlloc;
    AlignedFree = JoltFree;
    Trace = NoopTrace;

    Factory::sInstance = new Factory();

    // Register only the shapes exposed by this ABI (identical on native and WASM).
    CollisionDispatch::sInit();
    ConvexShape::sRegister();
    SphereShape::sRegister();
    BoxShape::sRegister();
    CapsuleShape::sRegister();
    CylinderShape::sRegister();
    ConvexHullShape::sRegister();
    HeightFieldShape::sRegister();
    RotatedTranslatedShape::sRegister();
    if (PhysicsMaterial::sDefault == nullptr) {
        PhysicsMaterial::sDefault = new PhysicsMaterialSimple("Default", Color::sGrey);
    }
    g_jolt_initialized.store(true, std::memory_order_release);
}

std::shared_ptr<WorldContext> LookupWorld(uint32_t world) {
    if (world == 0 || world == IJ_INVALID_HANDLE) return nullptr;
    OptionalSharedLock lock(g_registry_mutex);
    if (world > g_worlds.size()) return nullptr;
    return g_worlds[world - 1];
}

constexpr size_t kMaxRetainedQueryScratch = 65536u;

template <typename T>
inline void TrimScratchVector(std::vector<T>& v) {
    v.clear();
    if (v.capacity() > kMaxRetainedQueryScratch) {
        std::vector<T>().swap(v);
    }
}

inline uint32_t FloatBits(float v) {
    uint32_t bits = 0;
    std::memcpy(&bits, &v, sizeof(bits));
    return bits;
}

struct QueryShapeKey {
    uint32_t kind = 0;
    uint32_t is_planar = 0;
    uint32_t d0 = 0;
    uint32_t d1 = 0;
    uint32_t d2 = 0;
    bool operator==(const QueryShapeKey& o) const {
        return kind == o.kind && is_planar == o.is_planar &&
               d0 == o.d0 && d1 == o.d1 && d2 == o.d2;
    }
};

struct QueryShapeCache {
    static constexpr size_t kSlots = 8;
    struct Entry {
        QueryShapeKey key{};
        const Shape*  shape = nullptr;
    };
    Entry entries[kSlots]{};
#if !defined(__wasm__)
    ~QueryShapeCache() {
        if (!g_jolt_initialized.load(std::memory_order_acquire)) return;
        for (auto& e : entries) {
            if (e.shape) {
                e.shape->Release();
                e.shape = nullptr;
            }
        }
    }
#endif
};

struct QueryShapeHandle {
    RefConst<Shape> owned;
    const Shape*    ptr = nullptr;
    const Shape* Get() const { return ptr; }
};

bool TryMakePrimitiveQueryKey(
    uint32_t       shape_kind,
    bool           is_planar,
    const float    half_extents[3],
    float          radius,
    float          half_height,
    QueryShapeKey& out_key,
    bool&          out_invalid)
{
    out_invalid = false;
    out_key = {shape_kind, is_planar ? 1u : 0u, 0u, 0u, 0u};
    if (is_planar) {
        switch (shape_kind) {
            case IJ_SHAPE2D_CIRCLE:
                if (!std::isfinite(radius)) { out_invalid = true; return false; }
                out_key.d0 = FloatBits(std::max(radius, IJ_MIN_SHAPE_DIM));
                return true;
            case IJ_SHAPE2D_BOX:
                if (!std::isfinite(half_extents[0]) || !std::isfinite(half_extents[1])) { out_invalid = true; return false; }
                out_key.d0 = FloatBits(std::max(half_extents[0], IJ_MIN_SHAPE_DIM));
                out_key.d1 = FloatBits(std::max(half_extents[1], IJ_MIN_SHAPE_DIM));
                return true;
            case IJ_SHAPE2D_CAPSULE:
                if (!std::isfinite(radius) || !std::isfinite(half_height)) { out_invalid = true; return false; }
                out_key.d0 = FloatBits(std::max(radius, IJ_MIN_SHAPE_DIM));
                out_key.d1 = FloatBits(std::max(half_height, IJ_MIN_SHAPE_DIM));
                return true;
            default:
                return false;
        }
    }
    switch (shape_kind) {
        case IJ_SHAPE3D_BOX:
            if (!IsFinite3(half_extents)) { out_invalid = true; return false; }
            out_key.d0 = FloatBits(std::max(half_extents[0], IJ_MIN_SHAPE_DIM));
            out_key.d1 = FloatBits(std::max(half_extents[1], IJ_MIN_SHAPE_DIM));
            out_key.d2 = FloatBits(std::max(half_extents[2], IJ_MIN_SHAPE_DIM));
            return true;
        case IJ_SHAPE3D_SPHERE:
            if (!std::isfinite(radius)) { out_invalid = true; return false; }
            out_key.d0 = FloatBits(std::max(radius, IJ_MIN_SHAPE_DIM));
            return true;
        case IJ_SHAPE3D_CAPSULE:
        case IJ_SHAPE3D_CYLINDER:
            if (!std::isfinite(radius) || !std::isfinite(half_height)) { out_invalid = true; return false; }
            out_key.d0 = FloatBits(std::max(radius, IJ_MIN_SHAPE_DIM));
            out_key.d1 = FloatBits(std::max(half_height, IJ_MIN_SHAPE_DIM));
            return true;
        default:
            return false;
    }
}

QueryShapeHandle AcquireQueryShape(
    uint32_t     shape_kind,
    bool         is_planar,
    const float  half_extents[3],
    float        radius,
    float        half_height,
    const float* hull_verts,
    uint32_t     hull_vert_count)
{
    QueryShapeHandle handle;
    QueryShapeKey key{};
    bool invalid = false;
    if (!TryMakePrimitiveQueryKey(shape_kind, is_planar, half_extents, radius, half_height, key, invalid)) {
        if (invalid) return handle;
        handle.owned = BuildShape(shape_kind, is_planar, half_extents, radius, half_height, 1000.0f, hull_verts, hull_vert_count);
        handle.ptr = handle.owned.GetPtr();
        return handle;
    }

    IJ_THREAD_LOCAL QueryShapeCache cache;
    for (size_t i = 0; i < QueryShapeCache::kSlots; ++i) {
        auto& e = cache.entries[i];
        if (e.shape && e.key == key) {
            if (i > 0) {
                auto hit = e;
                for (size_t j = i; j > 0; --j) cache.entries[j] = cache.entries[j - 1];
                cache.entries[0] = hit;
            }
            handle.ptr = cache.entries[0].shape;
            return handle;
        }
    }

    RefConst<Shape> built = BuildShape(shape_kind, is_planar, half_extents, radius, half_height, 1000.0f, nullptr, 0u);
    if (built == nullptr) return handle;

    const Shape* raw = built.GetPtr();
    raw->AddRef();
    if (const Shape* evicted = cache.entries[QueryShapeCache::kSlots - 1].shape) {
        evicted->Release();
    }
    for (size_t j = QueryShapeCache::kSlots - 1; j > 0; --j) {
        cache.entries[j] = cache.entries[j - 1];
    }
    cache.entries[0] = {key, raw};
    handle.ptr = raw;
    return handle;
}

BitmaskGroupFilter& OwnFilter(BodyRecord& rec) {
    if (rec.own_filter == nullptr) {
        rec.own_filter = new BitmaskGroupFilter();
        rec.own_filter->self = rec.body_id;
        rec.body->GetCollisionGroup().SetGroupFilter(rec.own_filter);
    }
    return *rec.own_filter;
}

// The two bodies of a joint do not collide with each other.
void PartBodies(BodyRecord& a, BodyRecord& b) {
    OwnFilter(a).joined.push_back(b.body_id);
    OwnFilter(b).joined.push_back(a.body_id);
}

void RemoveJointLocked(WorldContext& w, uint32_t joint_handle) {
    JointRecord* jr = w.GetJoint(joint_handle);
    if (!jr) return;
    if (jr->parts_bodies) {
        BodyRecord& a = *w.GetBody(jr->body_a_handle);
        BodyRecord& b = *w.GetBody(jr->body_b_handle);
        auto forget = [](std::vector<BodyID>& joined, BodyID other) { joined.erase(std::find(joined.begin(), joined.end(), other)); };
        forget(a.own_filter->joined, b.body_id);
        forget(b.own_filter->joined, a.body_id);
    }
    if (jr->constraint != nullptr) {
        w.system.RemoveConstraint(jr->constraint.GetPtr());
        jr->constraint = nullptr;
    }
    // What the joint held up or kept apart moves now, also when it was at rest.
    for (uint32_t handle : {jr->body_a_handle, jr->body_b_handle}) {
        const BodyRecord* rec = w.GetBody(handle);
        if (rec && rec->kind != IJ_BODY_STATIC) w.system.GetBodyInterfaceNoLock().ActivateBody(rec->body_id);
    }
    jr->alive = false;
    jr->body_a_handle = IJ_INVALID_HANDLE;
    jr->body_b_handle = IJ_INVALID_HANDLE;
    w.free_joints.push_back(joint_handle);
    --w.live_joint_count;
}

inline bool IsHitBetter(float dist_a, uint64_t ent_a, float dist_b, uint64_t ent_b) {
    const int cmp = CompareFloatTotal(dist_a, dist_b);
    return (cmp != 0) ? (cmp < 0) : (ent_a < ent_b);
}

inline bool CompareHitOrder(const IjQueryHit& a, const IjQueryHit& b) {
    return IsHitBetter(a.distance, a.entity_raw, b.distance, b.entity_raw);
}

class DeterministicRayCollector final : public CastRayCollector {
    const BodyLockInterfaceNoLock& bodies_;
    Vec3                           origin_;
    Vec3                           unit_dir_;
    float                          max_dist_;
    bool                           is_planar_;
    bool                           nearest_only_;
    std::vector<IjQueryHit>*       hits_;
    BodyID                         best_body_id_;
    SubShapeID                     best_sub_shape_id_;
    float                          best_fraction_ = 0.0f;
    float                          best_dist_ = 0.0f;
    uint64_t                       best_entity_raw_ = 0u;

    IjQueryHit BuildHit(const Body* body, SubShapeID sub_shape_id, float fraction, float dist, uint64_t ent) const {
        Vec3 pt = origin_ + unit_dir_ * dist;
        Vec3 n = (fraction > 0.0f)
            ? body->GetWorldSpaceSurfaceNormal(sub_shape_id, RVec3(pt))
            : -unit_dir_;
        if (is_planar_) {
            pt.SetZ(0.0f);
            n.SetZ(0.0f);
        }
        const float n_len_sq = n.LengthSq();
        n = (n_len_sq > 1e-12f) ? (n / std::sqrt(n_len_sq)) : -unit_dir_;

        IjQueryHit hit{};
        hit.entity_raw = ent;
        hit.distance = dist;
        hit.point[0] = pt.GetX();
        hit.point[1] = pt.GetY();
        hit.point[2] = pt.GetZ();
        hit.normal[0] = n.GetX();
        hit.normal[1] = n.GetY();
        hit.normal[2] = n.GetZ();
        return hit;
    }

public:
    bool has_best = false;

    DeterministicRayCollector(
        const BodyLockInterfaceNoLock& bodies,
        Vec3 origin, Vec3 unit_dir, float max_dist, bool is_planar, bool nearest_only,
        std::vector<IjQueryHit>* hits)
        : bodies_(bodies), origin_(origin), unit_dir_(unit_dir),
          max_dist_(max_dist), is_planar_(is_planar), nearest_only_(nearest_only), hits_(hits) {}

    void AddHit(const RayCastResult& r) override {
        const Body* body = bodies_.TryGetBody(r.mBodyID);
        if (!body) return;
        const float dist = r.mFraction * max_dist_;
        const uint64_t ent = body->GetUserData();

        if (nearest_only_) {
            if (!has_best || IsHitBetter(dist, ent, best_dist_, best_entity_raw_)) {
                has_best = true;
                best_body_id_ = r.mBodyID;
                best_sub_shape_id_ = r.mSubShapeID2;
                best_fraction_ = r.mFraction;
                best_dist_ = dist;
                best_entity_raw_ = ent;
                // Keep equal-fraction candidates eligible so lowest entity_raw wins ties.
                UpdateEarlyOutFraction(std::nextafter(r.mFraction, FLT_MAX));
            }
            return;
        }
        hits_->push_back(BuildHit(body, r.mSubShapeID2, r.mFraction, dist, ent));
    }

    bool ResolveBest(IjQueryHit& out) const {
        if (!has_best) return false;
        const Body* body = bodies_.TryGetBody(best_body_id_);
        if (!body) return false;
        out = BuildHit(body, best_sub_shape_id_, best_fraction_, best_dist_, best_entity_raw_);
        return true;
    }
};

class DeterministicShapeCastCollector final : public CastShapeCollector {
    const BodyLockInterfaceNoLock& bodies_;
    Vec3                           unit_dir_;
    float                          max_dist_;
    bool                           is_planar_;
    float                          best_dist_ = 0.0f;
    uint64_t                       best_entity_raw_ = 0u;
    Vec3                           best_contact_point_ = Vec3::sZero();
    Vec3                           best_penetration_axis_ = Vec3::sZero();
public:
    bool has_best = false;

    DeterministicShapeCastCollector(
        const BodyLockInterfaceNoLock& bodies, Vec3 unit_dir, float max_dist, bool is_planar)
        : bodies_(bodies), unit_dir_(unit_dir), max_dist_(max_dist), is_planar_(is_planar) {}

    void AddHit(const ShapeCastResult& r) override {
        const Body* body = bodies_.TryGetBody(r.mBodyID2);
        if (!body) return;
        const float dist = r.mFraction * max_dist_;
        const uint64_t ent = body->GetUserData();
        if (!has_best || IsHitBetter(dist, ent, best_dist_, best_entity_raw_)) {
            has_best = true;
            best_dist_ = dist;
            best_entity_raw_ = ent;
            best_contact_point_ = r.mContactPointOn2;
            best_penetration_axis_ = r.mPenetrationAxis;
            UpdateEarlyOutFraction(std::nextafter(r.mFraction, FLT_MAX));
        }
    }

    void ResolveBest(IjQueryHit& out) const {
        Vec3 pt = best_contact_point_;
        Vec3 n = -best_penetration_axis_;
        if (is_planar_) {
            pt.SetZ(0.0f);
            n.SetZ(0.0f);
        }
        const float n_len_sq = n.LengthSq();
        n = (n_len_sq > 1e-12f) ? (n / std::sqrt(n_len_sq)) : -unit_dir_;

        out = {};
        out.entity_raw = best_entity_raw_;
        out.distance = best_dist_;
        out.point[0] = pt.GetX();
        out.point[1] = pt.GetY();
        out.point[2] = pt.GetZ();
        out.normal[0] = n.GetX();
        out.normal[1] = n.GetY();
        out.normal[2] = n.GetZ();
    }
};

class OverlapShapeEntityCollector final : public CollideShapeCollector {
    const BodyLockInterfaceNoLock& bodies_;
    std::vector<uint64_t>&         entities_;
public:
    OverlapShapeEntityCollector(const BodyLockInterfaceNoLock& bodies, std::vector<uint64_t>& entities)
        : bodies_(bodies), entities_(entities) {}
    void AddHit(const CollideShapeResult& r) override {
        const Body* body = bodies_.TryGetBody(r.mBodyID2);
        if (body) entities_.push_back(body->GetUserData());
    }
};

class OverlapPointEntityCollector final : public CollidePointCollector {
    const BodyLockInterfaceNoLock& bodies_;
    std::vector<uint64_t>&         entities_;
public:
    OverlapPointEntityCollector(const BodyLockInterfaceNoLock& bodies, std::vector<uint64_t>& entities)
        : bodies_(bodies), entities_(entities) {}
    void AddHit(const CollidePointResult& r) override {
        const Body* body = bodies_.TryGetBody(r.mBodyID);
        if (body) entities_.push_back(body->GetUserData());
    }
};

uint32_t WriteSortedUniqueEntities(std::vector<uint64_t>& entities, uint64_t* out, uint32_t capacity) {
    if (entities.size() > 1u) {
        std::sort(entities.begin(), entities.end());
        entities.erase(std::unique(entities.begin(), entities.end()), entities.end());
    }
    const uint32_t total = static_cast<uint32_t>(entities.size());
    if (out && capacity > 0 && total > 0) {
        const uint32_t count = std::min(total, capacity);
        std::memcpy(out, entities.data(), count * sizeof(uint64_t));
    }
    return total;
}

bool ExecuteRaycastNearest(
    const WorldContext& w,
    const float         origin_in[3],
    const float         dir_in[3],
    float               max_distance,
    bool                is_planar,
    uint32_t            mask,
    bool                include_sensors,
    const uint64_t*     exclude_entities,
    uint32_t            exclude_count,
    IjQueryHit*         out_hit)
{
    if (mask == 0u || !IsFinite3(origin_in) || !IsFinite3(dir_in)) return false;
    if (!std::isfinite(max_distance) || max_distance <= 0.0f) return false;

    const Vec3 origin(origin_in[0], origin_in[1], is_planar ? 0.0f : origin_in[2]);
    Vec3 dir(dir_in[0], dir_in[1], is_planar ? 0.0f : dir_in[2]);
    const float len_sq = dir.LengthSq();
    if (len_sq <= 1e-16f) return false;
    const Vec3 unit_dir = dir / std::sqrt(len_sq);

    const RRayCast ray(RVec3(origin), unit_dir * max_distance);
    RayCastSettings settings;
    settings.mBackFaceModeTriangles = EBackFaceMode::IgnoreBackFaces;
    settings.mBackFaceModeConvex = EBackFaceMode::IgnoreBackFaces;
    settings.mTreatConvexAsSolid = true;

    DeterministicRayCollector collector(
        w.system.GetBodyLockInterfaceNoLock(), origin, unit_dir, max_distance, is_planar, true, nullptr);
    PlanarBpFilter bp_filter(is_planar);
    PlanarObjFilter obj_filter(is_planar);
    QueryBodyFilter body_filter(mask, exclude_entities, exclude_count, include_sensors);
    ShapeFilter shape_filter;

    w.system.GetNarrowPhaseQueryNoLock().CastRay(ray, settings, collector, bp_filter, obj_filter, body_filter, shape_filter);

    if (!collector.has_best) return false;
    if (out_hit && !collector.ResolveBest(*out_hit)) return false;
    return true;
}

bool ExecuteShapeCast(
    const WorldContext& w,
    uint32_t            shape_kind,
    bool                is_planar,
    const float         half_extents[3],
    float               radius,
    float               half_height,
    const float*        hull_verts,
    uint32_t            hull_vert_count,
    const float         position[3],
    const float         rotation[4],
    const float         direction[3],
    float               max_distance,
    uint32_t            mask,
    bool                include_sensors,
    const uint64_t*     exclude_entities,
    uint32_t            exclude_count,
    IjQueryHit*         out_hit)
{
    if (mask == 0u || !IsFinite3(position) || !IsFinite3(direction)) return false;
    if (!std::isfinite(max_distance) || max_distance <= 0.0f) return false;

    Vec3 dir(direction[0], direction[1], is_planar ? 0.0f : direction[2]);
    const float len_sq = dir.LengthSq();
    if (len_sq <= 1e-16f) return false;
    const Vec3 unit_dir = dir / std::sqrt(len_sq);

    QueryShapeHandle shape = AcquireQueryShape(
        shape_kind, is_planar, half_extents, radius, half_height,
        hull_verts, hull_vert_count);
    if (shape.Get() == nullptr) return false;

    const RVec3 pos(position[0], position[1], is_planar ? 0.0f : position[2]);
    const Quat rot = SanitizeQuat(rotation[0], rotation[1], rotation[2], rotation[3], is_planar);
    const RMat44 world_tf = RMat44::sRotationTranslation(rot, pos);
    const RShapeCast sc = RShapeCast::sFromWorldTransform(shape.Get(), Vec3::sOne(), world_tf, unit_dir * max_distance);

    ShapeCastSettings settings;
    settings.mBackFaceModeTriangles = EBackFaceMode::IgnoreBackFaces;
    settings.mBackFaceModeConvex = EBackFaceMode::IgnoreBackFaces;
    settings.mReturnDeepestPoint = true;

    DeterministicShapeCastCollector collector(w.system.GetBodyLockInterfaceNoLock(), unit_dir, max_distance, is_planar);
    PlanarBpFilter bp_filter(is_planar);
    PlanarObjFilter obj_filter(is_planar);
    QueryBodyFilter body_filter(mask, exclude_entities, exclude_count, include_sensors);
    ShapeFilter shape_filter;

    w.system.GetNarrowPhaseQueryNoLock().CastShape(
        sc, settings, RVec3::sZero(), collector, bp_filter, obj_filter, body_filter, shape_filter);

    if (!collector.has_best) return false;
    if (out_hit) collector.ResolveBest(*out_hit);
    return true;
}

uint32_t CollectOverlapShape(
    const WorldContext&    w,
    uint32_t               shape_kind,
    bool                   is_planar,
    const float            half_extents[3],
    float                  radius,
    float                  half_height,
    const float*           hull_verts,
    uint32_t               hull_vert_count,
    const float            position[3],
    const float            rotation[4],
    uint32_t               mask,
    bool                   include_sensors,
    const uint64_t*        exclude_entities,
    uint32_t               exclude_count,
    std::vector<uint64_t>& entities)
{
    entities.clear();
    if (mask == 0u || !IsFinite3(position)) return 0u;

    QueryShapeHandle shape = AcquireQueryShape(
        shape_kind, is_planar, half_extents, radius, half_height,
        hull_verts, hull_vert_count);
    if (shape.Get() == nullptr) return 0u;

    const RVec3 pos(position[0], position[1], is_planar ? 0.0f : position[2]);
    const Quat rot = SanitizeQuat(rotation[0], rotation[1], rotation[2], rotation[3], is_planar);
    const RMat44 com_tf = RMat44::sRotationTranslation(rot, pos).PreTranslated(shape.Get()->GetCenterOfMass());

    CollideShapeSettings settings;
    OverlapShapeEntityCollector collector(w.system.GetBodyLockInterfaceNoLock(), entities);
    PlanarBpFilter bp_filter(is_planar);
    PlanarObjFilter obj_filter(is_planar);
    QueryBodyFilter body_filter(mask, exclude_entities, exclude_count, include_sensors);
    ShapeFilter shape_filter;

    w.system.GetNarrowPhaseQueryNoLock().CollideShape(
        shape.Get(), Vec3::sOne(), com_tf, settings, RVec3::sZero(),
        collector, bp_filter, obj_filter, body_filter, shape_filter);

    if (entities.size() > 1u) {
        std::sort(entities.begin(), entities.end());
        entities.erase(std::unique(entities.begin(), entities.end()), entities.end());
    }
    return static_cast<uint32_t>(entities.size());
}

MotorSettings* MotorOf(const JointRecord& joint) {
    if (!joint.alive) return nullptr;
    if (joint.kind == IJ_JOINT_HINGE) return &static_cast<HingeConstraint*>(joint.constraint.GetPtr())->GetMotorSettings();
    if (joint.kind == IJ_JOINT_SLIDER) return &static_cast<SliderConstraint*>(joint.constraint.GetPtr())->GetMotorSettings();
    return nullptr;
}

void CaptureWorld(const WorldContext& w, WorldImage& image) {
    image.state = w;
    image.constraints = w.system.GetConstraints();

    StateBytes& to = image.motion;
    to.Clear();
    w.system.SaveState(to);
    // What Jolt takes for settings that never change, but this file changes.
    for (const BodyRecord& rec : w.bodies) {
        if (!rec.alive || rec.kind != IJ_BODY_DYNAMIC) continue;
        const MotionProperties& motion = *rec.body->GetMotionProperties();
        to.Write(motion.GetGravityFactor());
        to.Write(motion.GetLinearDamping());
        to.Write(motion.GetAngularDamping());
    }
    for (const JointRecord& joint : w.joints) {
        if (const MotorSettings* motor = MotorOf(joint)) motor->SaveBinaryState(to);
    }
    for (const CharacterRecord& rec : w.characters) {
        if (rec.alive) rec.character->SaveState(to);
    }
}

// Puts exactly the bodies of the image into the system, under the numbers they had. Jolt steps the same whatever order it got them in.
void GoBackToBodies(WorldContext& w, const WorldImage& image) {
    BodyInterface& bi = w.system.GetBodyInterfaceNoLock();
    BodyIDVector gone, back;
    const size_t slots = std::max(w.bodies.size(), image.state.bodies.size());
    for (size_t i = 0; i < slots; ++i) {
        const BodyRecord* is = i < w.bodies.size() && w.bodies[i].alive ? &w.bodies[i] : nullptr;
        const BodyRecord* was = i < image.state.bodies.size() && image.state.bodies[i].alive ? &image.state.bodies[i] : nullptr;
        if ((is ? is->body : nullptr) == (was ? was->body : nullptr)) continue;
        if (is) gone.push_back(is->body_id);
        if (was) back.push_back(was->body_id);
    }
    if (!gone.empty()) {
        bi.RemoveBodies(gone.data(), static_cast<int>(gone.size()));
        bi.UnassignBodyIDs(gone.data(), static_cast<int>(gone.size()), nullptr);
    }
    if (!back.empty()) {
        for (BodyID id : back) bi.AssignBodyID(image.state.bodies[id.GetIndex()].body.get(), id);
        const int count = static_cast<int>(back.size());
        bi.AddBodiesFinalize(back.data(), count, bi.AddBodiesPrepare(back.data(), count), EActivation::DontActivate);
        w.nodes_since_step += static_cast<uint32_t>(count) / 2u + 16u;
    }
}

bool GoBackTo(WorldContext& w, WorldImage& image) {
    const Constraints constraints = w.system.GetConstraints();
    const bool same_joints = constraints == image.constraints;
    if (!same_joints) {
        for (const Ref<Constraint>& constraint : constraints) w.system.RemoveConstraint(constraint.GetPtr());
    }
    GoBackToBodies(w, image);
    w.nodes_since_step += (w.bodies_added_since_opt + 2u) / 3u;  // the count goes back, but not the nodes
    static_cast<WorldState&>(w) = image.state;
    if (!same_joints) {
        for (const Ref<Constraint>& constraint : image.constraints) w.system.AddConstraint(constraint.GetPtr());
        for (BodyRecord& rec : w.bodies) {
            if (!rec.alive) continue;
            rec.own_filter = nullptr;
            rec.body->GetCollisionGroup().SetGroupFilter(w.group_filter);
        }
        for (const JointRecord& joint : w.joints) {
            if (joint.alive && joint.parts_bodies) PartBodies(*w.GetBody(joint.body_a_handle), *w.GetBody(joint.body_b_handle));
        }
    }

    StateBytes& from = image.motion;
    from.Rewind();
    if (!w.system.RestoreState(from)) return false;
    for (const BodyRecord& rec : w.bodies) {
        if (!rec.alive || rec.kind != IJ_BODY_DYNAMIC) continue;
        MotionProperties& motion = *rec.body->GetMotionProperties();
        float gravity_factor, linear_damping, angular_damping;
        from.Read(gravity_factor);
        from.Read(linear_damping);
        from.Read(angular_damping);
        motion.SetGravityFactor(gravity_factor);
        motion.SetLinearDamping(linear_damping);
        motion.SetAngularDamping(angular_damping);
    }
    for (const JointRecord& joint : w.joints) {
        if (MotorSettings* motor = MotorOf(joint)) motor->RestoreBinaryState(from);
    }
    for (const CharacterRecord& rec : w.characters) {
        if (rec.alive) rec.character->RestoreState(from);
    }
    w.SpareNodes();
    return true;
}

} // namespace

extern "C" {

IJ_API void* ij_alloc(uint32_t size) {
    return std::malloc(size > 0 ? static_cast<size_t>(size) : 1u);
}

IJ_API void ij_free(void* ptr) {
    std::free(ptr);
}

IJ_API uint32_t ij_version(void) {
    return IJ_ABI_VERSION;
}

// The most that JoltPhysicsPlugin's config allows, on every target the same.
static constexpr uint32_t kMaxBodies = 8388608, kMaxBodyPairs = 107374182, kMaxContactConstraints = 8521760;
static_assert(kMaxBodies <= PhysicsSystem::cMaxBodiesLimit);
static_assert(kMaxBodyPairs <= PhysicsSystem::cMaxBodyPairsLimit);
static_assert(kMaxContactConstraints <= PhysicsSystem::cMaxContactConstraintsLimit);

// Jolt writes to what an allocation answers without looking at it. So ask first for all that a world takes: two caches
// of contacts when it is made, and the constraints in its first step.
static bool HasMemoryForWorld(uint64_t bodies, uint64_t pairs, uint64_t constraints)
{
    constexpr uint64_t body_bytes = 64, pair_bytes = 40, manifold_bytes = 256, bucket_bytes = 2 * sizeof(uint32_t);
    const uint64_t cache = pairs * (pair_bytes + bucket_bytes) + constraints * (manifold_bytes + bucket_bytes);
    const uint64_t bytes = bodies * body_bytes + 2 * cache + constraints * ContactConstraintManager::cMaxConstraintSize;
    if (bytes > SIZE_MAX) return false;
    void* const memory = Allocate(static_cast<size_t>(bytes));
    if (memory == nullptr) return false;
    Free(memory);
    return true;
}

IJ_API uint32_t ij_world_create(
    uint32_t max_bodies,
    uint32_t max_body_pairs,
    uint32_t max_contact_constraints,
    int32_t  worker_threads,
    uint32_t velocity_iterations,
    uint32_t position_iterations)
{
    OptionalUniqueLock lock(g_registry_mutex);
    EnsureJoltInitializedLocked();

    const uint32_t mb = std::max(max_bodies, 16u);
    const uint32_t mbp = std::max(max_body_pairs, 64u);
    const uint32_t mcc = std::max(max_contact_constraints, 64u);
    // By the number of bodies Jolt has just enough nodes for the trees of its broad phase, the old one and the new one of a step. When bodies
    // come and go by the thousand in between, it needs more: so it hears of twice as many, and ij_body_create keeps to the limit.
    const uint32_t jolt_bodies = std::min(mb, kMaxBodies / 2u) * 2u;
    if (mb > kMaxBodies || mbp > kMaxBodyPairs || mcc > kMaxContactConstraints || !HasMemoryForWorld(jolt_bodies, mbp, mcc)) return 0;

    auto w = std::make_shared<WorldContext>();
    w->max_bodies = mb;
    w->group_filter = new BitmaskGroupFilter();

#if defined(__wasm__)
    const uint32_t temp_bytes = static_cast<uint32_t>(std::clamp<uint64_t>(static_cast<uint64_t>(mb) * 256ull, 512ull * 1024ull, 2ull * 1024ull * 1024ull));
    w->job_system = std::make_unique<JobSystemSingleThreaded>(cMaxPhysicsJobs);
    w->is_multithread = false;
    w->worker_threads = 0;
    (void)worker_threads;
#else
    const uint32_t temp_bytes = static_cast<uint32_t>(std::clamp<uint64_t>(static_cast<uint64_t>(mb) * 512ull, 1ull * 1024ull * 1024ull, 16ull * 1024ull * 1024ull));
    if (worker_threads > 0) {
        const uint32_t wt = static_cast<uint32_t>(worker_threads);
        w->job_system = std::make_unique<JobSystemThreadPool>(cMaxPhysicsJobs, cMaxPhysicsBarriers, static_cast<int>(wt));
        w->is_multithread = true;
        w->worker_threads = wt;
    } else {
        w->job_system = std::make_unique<JobSystemSingleThreaded>(cMaxPhysicsJobs);
        w->is_multithread = false;
        w->worker_threads = 0;
    }
#endif
    w->temp_alloc = std::make_unique<TempAllocatorImplWithMallocFallback>(temp_bytes);
    w->contact_listener = std::make_unique<WorldContactListener>(w.get());

    w->system.Init(jolt_bodies, 0, mbp, mcc, w->bp_iface, w->obj_vs_bp, w->obj_pair);
    w->system.SetGravity(w->gravity);
    w->system.SetContactListener(w->contact_listener.get());

    PhysicsSettings settings = w->system.GetPhysicsSettings();
    if (velocity_iterations >= 2u) settings.mNumVelocitySteps = velocity_iterations;
    if (position_iterations >= 1u) settings.mNumPositionSteps = position_iterations;
    w->system.SetPhysicsSettings(settings);

    uint32_t handle = 0;
    if (!g_free_worlds.empty()) {
        handle = g_free_worlds.back();
        g_free_worlds.pop_back();
        g_worlds[handle - 1] = std::move(w);
    } else {
        g_worlds.push_back(std::move(w));
        handle = static_cast<uint32_t>(g_worlds.size());
    }
    return handle;
}

IJ_API void ij_world_destroy(uint32_t world) {
    std::shared_ptr<WorldContext> owned;
    {
        OptionalUniqueLock lock(g_registry_mutex);
        if (world == 0 || world == IJ_INVALID_HANDLE || world > g_worlds.size()) return;
        owned = std::move(g_worlds[world - 1]);
        if (!owned) return;
        g_free_worlds.push_back(world);
    }
    owned.reset();
}

IJ_API void ij_world_set_gravity(uint32_t world, float gx, float gy, float gz) {
    auto w = LookupWorld(world);
    if (!w || !std::isfinite(gx) || !std::isfinite(gy) || !std::isfinite(gz)) return;
    const Vec3 next(gx, gy, gz);
    if (next == w->gravity) return;
    w->gravity = next;
    w->system.SetGravity(next);
    BodyInterface& bi = w->system.GetBodyInterfaceNoLock();
    for (const BodyRecord& rec : w->bodies) {
        if (rec.alive && rec.kind == IJ_BODY_DYNAMIC && !rec.dyn.override_gravity && rec.dyn.gravity_scale != 0.0f) {
            bi.ActivateBody(rec.body_id);
        }
    }
}

IJ_API uint32_t ij_body_create(
    uint32_t          world,
    const IjBodyDesc* desc,
    const float*      hull_verts,
    uint32_t          hull_vert_count)
{
    auto w = LookupWorld(world);
    if (!w || !desc || !IsFinite3(desc->position)) return IJ_INVALID_HANDLE;

    const bool is_planar = desc->is_planar != 0u;
    const bool is_ground = !is_planar && desc->shape_kind == IJ_SHAPE3D_HEIGHT_FIELD;
    if (is_ground && desc->kind != IJ_BODY_STATIC) return IJ_INVALID_HANDLE;
    RefConst<Shape> shape = is_ground ? BuildHeightField(hull_verts, hull_vert_count) : BuildShape(
        desc->shape_kind,
        is_planar,
        desc->half_extents,
        desc->radius,
        desc->half_height,
        desc->density,
        hull_verts,
        hull_vert_count);
    if (shape == nullptr) return IJ_INVALID_HANDLE;

    EMotionType motion = EMotionType::Static;
    ObjectLayer layer = is_planar ? Layers::kNonMoving2D : Layers::kNonMoving3D;
    EActivation activation = EActivation::DontActivate;
    if (desc->kind == IJ_BODY_DYNAMIC) {
        motion = EMotionType::Dynamic;
        layer = is_planar ? Layers::kMoving2D : Layers::kMoving3D;
        activation = EActivation::Activate;
    } else if (desc->kind == IJ_BODY_KINEMATIC) {
        motion = EMotionType::Kinematic;
        layer = is_planar ? Layers::kMoving2D : Layers::kMoving3D;
        activation = EActivation::Activate;
    }

    const RVec3 pos(desc->position[0], desc->position[1], is_planar ? 0.0f : desc->position[2]);
    const Quat rot = SanitizeQuat(desc->rotation[0], desc->rotation[1], desc->rotation[2], desc->rotation[3], is_planar);

    BodyCreationSettings bcs(shape, pos, rot, motion, layer);
    bcs.mUserData = desc->entity_raw;
    bcs.mFriction = (std::isfinite(desc->friction) && desc->friction >= 0.0f) ? desc->friction : 0.2f;
    bcs.mRestitution = (std::isfinite(desc->restitution) && desc->restitution >= 0.0f) ? desc->restitution : 0.0f;
    bcs.mIsSensor = (desc->collider_flags & IJ_COLLIDER_FLAG_SENSOR) != 0u;
    bcs.mAllowSleeping = (desc->body_flags & IJ_BODY_FLAG_CAN_SLEEP) != 0u;
    bcs.mMotionQuality = ((desc->body_flags & IJ_BODY_FLAG_CCD) != 0u)
        ? EMotionQuality::LinearCast
        : EMotionQuality::Discrete;
    // The edges between the triangles of level ground must not catch what slides over them.
    bcs.mEnhancedInternalEdgeRemoval = is_ground;
    bcs.mCollisionGroup = CollisionGroup(w->group_filter.GetPtr(), desc->layer_membership, desc->layer_filter);

    if (desc->kind == IJ_BODY_DYNAMIC) {
        if (is_planar) bcs.mAllowedDOFs = EAllowedDOFs::Plane2D;
        if (std::isfinite(desc->mass) && desc->mass > 0.0f) {
            bcs.mOverrideMassProperties = EOverrideMassProperties::CalculateInertia;
            bcs.mMassPropertiesOverride.mMass = desc->mass;
        }
        const float gs = std::isfinite(desc->dynamic.gravity_scale) ? desc->dynamic.gravity_scale : 1.0f;
        bcs.mGravityFactor = (desc->dynamic.override_gravity != 0u) ? 0.0f : gs;
        bcs.mLinearDamping = (std::isfinite(desc->dynamic.linear_damping) && desc->dynamic.linear_damping >= 0.0f)
            ? desc->dynamic.linear_damping : 0.05f;
        bcs.mAngularDamping = (std::isfinite(desc->dynamic.angular_damping) && desc->dynamic.angular_damping >= 0.0f)
            ? desc->dynamic.angular_damping : 0.05f;
    }

    if (desc->kind != IJ_BODY_STATIC) {
        if (IsFinite3(desc->linear_velocity)) {
            bcs.mLinearVelocity = Vec3(
                desc->linear_velocity[0],
                desc->linear_velocity[1],
                is_planar ? 0.0f : desc->linear_velocity[2]);
        }
        if (IsFinite3(desc->angular_velocity)) {
            bcs.mAngularVelocity = Vec3(
                is_planar ? 0.0f : desc->angular_velocity[0],
                is_planar ? 0.0f : desc->angular_velocity[1],
                desc->angular_velocity[2]);
        }
    }

    const bool reused = !w->free_bodies.empty();
    if (!reused && w->bodies.size() >= w->max_bodies) return IJ_INVALID_HANDLE;

    BodyInterface& bi = w->system.GetBodyInterfaceNoLock();
    std::shared_ptr<Body> body(bi.CreateBodyWithoutID(bcs), [&bi](Body* dead) { bi.DestroyBodyWithoutID(dead); });

    const uint32_t handle = reused ? w->free_bodies.back() : static_cast<uint32_t>(w->bodies.size()) + 1u;
    // shortcut: Jolt walks its own list of free numbers when it is in another order than ours, which only going back brings
    // about. Hand over the bodies of many Colliders in one call when that shows.
    const uint8_t sequence = reused ? static_cast<uint8_t>(w->bodies[handle - 1].body_id.GetSequenceNumber() + 1u) : uint8_t(1);
    const BodyID id(handle - 1u, sequence);
    if (!bi.AssignBodyID(body.get(), id)) return IJ_INVALID_HANDLE;

    float actual_mass = 0.0f;
    if (desc->kind == IJ_BODY_DYNAMIC) {
        const float inv_mass = body->GetMotionProperties()->GetInverseMass();
        actual_mass = (inv_mass > 0.0f) ? (1.0f / inv_mass) : 0.0f;
    }

    bi.AddBody(id, activation);
    // What sleeps on ground that was there before does not notice that it is another one.
    if (is_ground) bi.ActivateBodiesInAABox(body->GetWorldSpaceBounds(), {}, {});

    if (reused) w->free_bodies.pop_back();
    else w->bodies.emplace_back();

    BodyRecord& rec = w->bodies[handle - 1];
    rec = {};
    rec.alive = true;
    rec.body_id = id;
    rec.body = std::move(body);
    rec.entity_raw = desc->entity_raw;
    rec.handle = handle;
    rec.kind = desc->kind;
    rec.is_planar = is_planar;
    rec.collider_flags = desc->collider_flags;
    rec.mass = actual_mass;
    rec.dyn = desc->dynamic;
    rec.was_active = bi.IsActive(id);
    rec.report_this_step = false;
    w->MarkDirty(rec);

    ++w->live_body_count;
    ++w->bodies_added_since_opt;
    w->SpareNodes();
    return handle;
}

IJ_API void ij_body_destroy(uint32_t world, uint32_t body_handle) {
    auto w = LookupWorld(world);
    if (!w) return;
    BodyRecord* rec = w->GetBody(body_handle);
    if (!rec) return;

    // Remove joints attached to this body before destroying it.
    for (uint32_t i = 0; i < w->joints.size(); ++i) {
        const JointRecord& jr = w->joints[i];
        if (jr.alive && (jr.body_a_handle == body_handle || jr.body_b_handle == body_handle)) {
            RemoveJointLocked(*w, i + 1u);
        }
    }

    // Emit deduplicated end events for all active contact/sensor pairs involving this body.
    const BodyID dead_id = rec->body_id;
    for (auto it = w->active_contacts.begin(); it != w->active_contacts.end(); ) {
        if (it->second.body1_id == dead_id || it->second.body2_id == dead_id) {
            w->PushEnded(it->second);
            it = w->active_contacts.erase(it);
        } else {
            ++it;
        }
    }

    BodyInterface& bi = w->system.GetBodyInterfaceNoLock();
    bi.RemoveBody(dead_id);
    bi.UnassignBodyID(dead_id);

    rec->alive = false;
    rec->body = nullptr;
    rec->dirty = false;
    rec->report_this_step = false;
    rec->was_active = false;
    rec->own_filter = nullptr;
    w->free_bodies.push_back(body_handle);
    --w->live_body_count;
}

IJ_API void ij_body_set_pose(
    uint32_t world, uint32_t body_handle,
    float px, float py, float pz,
    float qx, float qy, float qz, float qw,
    uint32_t activate)
{
    auto w = LookupWorld(world);
    if (!w || !std::isfinite(px) || !std::isfinite(py) || !std::isfinite(pz)) return;
    BodyRecord* rec = w->GetBody(body_handle);
    if (!rec) return;

    const RVec3 pos(px, py, rec->is_planar ? 0.0f : pz);
    const Quat rot = SanitizeQuat(qx, qy, qz, qw, rec->is_planar);
    const EActivation act = (activate != 0u && rec->kind != IJ_BODY_STATIC)
        ? EActivation::Activate
        : EActivation::DontActivate;
    w->system.GetBodyInterfaceNoLock().SetPositionAndRotation(rec->body_id, pos, rot, act);
    w->MarkDirty(*rec);
}

IJ_API void ij_body_set_velocity(
    uint32_t world, uint32_t body_handle,
    float lx, float ly, float lz,
    float ax, float ay, float az,
    uint32_t activate)
{
    auto w = LookupWorld(world);
    if (!w) return;
    BodyRecord* rec = w->GetBody(body_handle);
    if (!rec || rec->kind == IJ_BODY_STATIC) return;
    if (!std::isfinite(lx) || !std::isfinite(ly) || !std::isfinite(lz) ||
        !std::isfinite(ax) || !std::isfinite(ay) || !std::isfinite(az)) return;

    const Vec3 lin(lx, ly, rec->is_planar ? 0.0f : lz);
    const Vec3 ang(rec->is_planar ? 0.0f : ax, rec->is_planar ? 0.0f : ay, az);
    BodyInterface& bi = w->system.GetBodyInterfaceNoLock();
    bi.SetLinearAndAngularVelocity(rec->body_id, lin, ang);
    if (activate != 0u) bi.ActivateBody(rec->body_id);
    w->MarkDirty(*rec);
}

IJ_API void ij_body_move_kinematic(
    uint32_t world, uint32_t body_handle,
    float px, float py, float pz,
    float qx, float qy, float qz, float qw,
    float dt)
{
    auto w = LookupWorld(world);
    if (!w || !std::isfinite(px) || !std::isfinite(py) || !std::isfinite(pz)) return;
    BodyRecord* rec = w->GetBody(body_handle);
    if (!rec || rec->kind != IJ_BODY_KINEMATIC) return;

    const RVec3 pos(px, py, rec->is_planar ? 0.0f : pz);
    const Quat rot = SanitizeQuat(qx, qy, qz, qw, rec->is_planar);
    BodyInterface& bi = w->system.GetBodyInterfaceNoLock();
    if (std::isfinite(dt) && dt > 0.0f) {
        bi.MoveKinematic(rec->body_id, pos, rot, dt);
    } else {
        bi.SetPositionAndRotation(rec->body_id, pos, rot, EActivation::Activate);
    }
    w->MarkDirty(*rec);
}

IJ_API void ij_body_add_force(
    uint32_t world, uint32_t body_handle,
    float fx, float fy, float fz,
    float tx, float ty, float tz)
{
    auto w = LookupWorld(world);
    if (!w) return;
    BodyRecord* rec = w->GetBody(body_handle);
    if (!rec || rec->kind != IJ_BODY_DYNAMIC) return;
    if (!std::isfinite(fx) || !std::isfinite(fy) || !std::isfinite(fz) ||
        !std::isfinite(tx) || !std::isfinite(ty) || !std::isfinite(tz)) return;

    const Vec3 f(fx, fy, rec->is_planar ? 0.0f : fz);
    const Vec3 t(rec->is_planar ? 0.0f : tx, rec->is_planar ? 0.0f : ty, tz);
    BodyInterface& bi = w->system.GetBodyInterfaceNoLock();
    if (f.LengthSq() > 0.0f) bi.AddForce(rec->body_id, f);
    if (t.LengthSq() > 0.0f) bi.AddTorque(rec->body_id, t);
}

IJ_API void ij_body_add_impulse(
    uint32_t world, uint32_t body_handle,
    float lx, float ly, float lz,
    float ax, float ay, float az)
{
    auto w = LookupWorld(world);
    if (!w) return;
    BodyRecord* rec = w->GetBody(body_handle);
    if (!rec || rec->kind != IJ_BODY_DYNAMIC) return;
    if (!std::isfinite(lx) || !std::isfinite(ly) || !std::isfinite(lz) ||
        !std::isfinite(ax) || !std::isfinite(ay) || !std::isfinite(az)) return;

    const Vec3 l(lx, ly, rec->is_planar ? 0.0f : lz);
    const Vec3 a(rec->is_planar ? 0.0f : ax, rec->is_planar ? 0.0f : ay, az);
    BodyInterface& bi = w->system.GetBodyInterfaceNoLock();
    if (l.LengthSq() > 0.0f) bi.AddImpulse(rec->body_id, l);
    if (a.LengthSq() > 0.0f) bi.AddAngularImpulse(rec->body_id, a);
}

IJ_API void ij_body_set_dynamic_props(
    uint32_t              world,
    uint32_t              body_handle,
    const IjDynamicProps* props)
{
    auto w = LookupWorld(world);
    if (!w || !props) return;
    BodyRecord* rec = w->GetBody(body_handle);
    if (!rec || rec->kind != IJ_BODY_DYNAMIC) return;

    const bool changed = std::memcmp(&rec->dyn, props, sizeof(IjDynamicProps)) != 0;
    rec->dyn = *props;

    Body* body = w->system.GetBodyLockInterfaceNoLock().TryGetBody(rec->body_id);
    if (!body) return;
    MotionProperties* mp = body->GetMotionProperties();
    const float gs = std::isfinite(props->gravity_scale) ? props->gravity_scale : 1.0f;
    mp->SetGravityFactor((props->override_gravity != 0u) ? 0.0f : gs);
    if (std::isfinite(props->linear_damping) && props->linear_damping >= 0.0f) {
        mp->SetLinearDamping(props->linear_damping);
    }
    if (std::isfinite(props->angular_damping) && props->angular_damping >= 0.0f) {
        mp->SetAngularDamping(props->angular_damping);
    }

    if (changed) {
        w->system.GetBodyInterfaceNoLock().ActivateBody(rec->body_id);
    }
}

IJ_API uint32_t ij_body_get_info(
    uint32_t     world,
    uint32_t     body_handle,
    IjBodyState* out_state)
{
    auto w = LookupWorld(world);
    if (!w || !out_state) return 0u;
    const BodyRecord* rec = w->GetBody(body_handle);
    if (!rec) return 0u;
    FillBodyState(*w, *rec, *out_state);
    return 1u;
}

IJ_API uint32_t ij_joint_create(uint32_t world, const IjJointDesc* desc) {
    auto w = LookupWorld(world);
    if (!w || !desc) return IJ_INVALID_HANDLE;
    if (!IsFinite3(desc->anchor_a) || !IsFinite3(desc->anchor_b)) return IJ_INVALID_HANDLE;

    const bool fixed_to_world = (desc->flags & IJ_JOINT_FLAG_FIXED_TO_WORLD) != 0u;
    const bool motor_pos = (desc->flags & IJ_JOINT_FLAG_MOTOR_POSITION) != 0u;

    BodyRecord* rb = w->GetBody(desc->body_b_handle);
    if (!rb) return IJ_INVALID_HANDLE;
    Body* body_b = w->system.GetBodyLockInterfaceNoLock().TryGetBody(rb->body_id);
    if (!body_b) return IJ_INVALID_HANDLE;

    BodyRecord* ra = nullptr;
    Body* body_a = &Body::sFixedToWorld;
    RVec3 p1(desc->anchor_a[0], desc->anchor_a[1], desc->anchor_a[2]);
    if (!fixed_to_world) {
        if (desc->body_a_handle == desc->body_b_handle) return IJ_INVALID_HANDLE;
        ra = w->GetBody(desc->body_a_handle);
        if (!ra) return IJ_INVALID_HANDLE;
        body_a = w->system.GetBodyLockInterfaceNoLock().TryGetBody(ra->body_id);
        if (!body_a) return IJ_INVALID_HANDLE;
        if (body_a->IsStatic() && body_b->IsStatic()) return IJ_INVALID_HANDLE;
        p1 = RVec3(Vec3(desc->anchor_a[0], desc->anchor_a[1], desc->anchor_a[2]) - body_a->GetShape()->GetCenterOfMass());
    } else if (body_b->IsStatic()) {
        return IJ_INVALID_HANDLE;
    }

    const RVec3 p2(Vec3(desc->anchor_b[0], desc->anchor_b[1], desc->anchor_b[2]) - body_b->GetShape()->GetCenterOfMass());
    const bool has_limits = std::isfinite(desc->min_limit) && std::isfinite(desc->max_limit) && (desc->min_limit <= desc->max_limit);
    const bool has_spring = std::isfinite(desc->spring_frequency) && desc->spring_frequency > 0.0f;
    const float damp = (std::isfinite(desc->spring_damping) && desc->spring_damping >= 0.0f) ? desc->spring_damping : 1.0f;

    Ref<TwoBodyConstraint> constraint;
    float limit_offset = 0.0f;

    switch (desc->kind) {
        case IJ_JOINT_FIXED: {
            FixedConstraintSettings s;
            s.mSpace = EConstraintSpace::LocalToBodyCOM;
            s.mAutoDetectPoint = false;
            s.mPoint1 = p1;
            s.mPoint2 = p2;
            // The same directions as each body sees them now, so the joint holds the rotation they start with.
            const Quat a_to_b = body_b->GetRotation().Conjugated() * body_a->GetRotation();
            s.mAxisX1 = Vec3::sAxisX();
            s.mAxisY1 = Vec3::sAxisY();
            s.mAxisX2 = a_to_b * Vec3::sAxisX();
            s.mAxisY2 = a_to_b * Vec3::sAxisY();
            constraint = s.Create(*body_a, *body_b);
            break;
        }
        case IJ_JOINT_POINT: {
            PointConstraintSettings s;
            s.mSpace = EConstraintSpace::LocalToBodyCOM;
            s.mPoint1 = p1;
            s.mPoint2 = p2;
            constraint = s.Create(*body_a, *body_b);
            break;
        }
        case IJ_JOINT_DISTANCE: {
            DistanceConstraintSettings s;
            s.mSpace = EConstraintSpace::LocalToBodyCOM;
            s.mPoint1 = p1;
            s.mPoint2 = p2;
            if (has_limits) {
                s.mMinDistance = std::max(0.0f, desc->min_limit);
                s.mMaxDistance = std::max(s.mMinDistance, desc->max_limit);
            } else {
                const RVec3 w1 = fixed_to_world ? p1 : body_a->GetCenterOfMassTransform() * p1;
                const RVec3 w2 = body_b->GetCenterOfMassTransform() * p2;
                const float cur = static_cast<float>((w2 - w1).Length());
                s.mMinDistance = cur;
                s.mMaxDistance = cur;
            }
            if (has_spring) {
                s.mLimitsSpringSettings.mMode = ESpringMode::FrequencyAndDamping;
                s.mLimitsSpringSettings.mFrequency = desc->spring_frequency;
                s.mLimitsSpringSettings.mDamping = damp;
            }
            constraint = s.Create(*body_a, *body_b);
            break;
        }
        case IJ_JOINT_HINGE: {
            const Vec3 a1 = SanitizeAxis(desc->axis_a, Vec3::sAxisY());
            const Vec3 a2 = SanitizeAxis(desc->axis_b, Vec3::sAxisY());
            Vec3 n1 = OrthoAxis(a1);
            const Vec3 n2 = OrthoAxis(a2);

            HingeConstraintSettings s;
            s.mSpace = EConstraintSpace::LocalToBodyCOM;
            s.mPoint1 = p1;
            s.mPoint2 = p2;
            s.mHingeAxis1 = a1;
            s.mHingeAxis2 = a2;
            if (has_limits) {
                float lo = std::clamp(desc->min_limit, -JPH_PI, JPH_PI);
                float hi = std::clamp(desc->max_limit, lo, JPH_PI);
                if (lo > 0.0f || hi < 0.0f) {
                    // Jolt requires limits to bracket 0; rotate reference normal by interval midpoint.
                    limit_offset = lo + 0.5f * (hi - lo);
                    n1 = Quat::sRotation(a1, limit_offset) * n1;
                    lo = std::clamp(lo - limit_offset, -JPH_PI, 0.0f);
                    hi = std::clamp(hi - limit_offset, 0.0f, JPH_PI);
                }
                s.mLimitsMin = lo;
                s.mLimitsMax = hi;
            }
            s.mNormalAxis1 = n1;
            s.mNormalAxis2 = n2;
            if (has_spring) {
                s.mLimitsSpringSettings.mMode = ESpringMode::FrequencyAndDamping;
                s.mLimitsSpringSettings.mFrequency = desc->spring_frequency;
                s.mLimitsSpringSettings.mDamping = damp;
            }
            constraint = s.Create(*body_a, *body_b);
            if (constraint != nullptr) {
                ApplyHingeMotor(
                    static_cast<HingeConstraint*>(constraint.GetPtr()),
                    desc->motor_target, desc->motor_max_force, motor_pos,
                    desc->spring_frequency, damp, limit_offset);
            }
            break;
        }
        case IJ_JOINT_SLIDER: {
            const Vec3 a1 = SanitizeAxis(desc->axis_a, Vec3::sAxisX());
            const Vec3 a2 = SanitizeAxis(desc->axis_b, Vec3::sAxisX());

            SliderConstraintSettings s;
            s.mSpace = EConstraintSpace::LocalToBodyCOM;
            s.mAutoDetectPoint = false;
            s.mPoint1 = p1;
            s.mPoint2 = p2;
            s.mSliderAxis1 = a1;
            s.mNormalAxis1 = OrthoAxis(a1);
            s.mSliderAxis2 = a2;
            s.mNormalAxis2 = OrthoAxis(a2);
            if (has_limits) {
                float lo = desc->min_limit;
                float hi = desc->max_limit;
                if (lo > 0.0f || hi < 0.0f) {
                    limit_offset = lo + 0.5f * (hi - lo);
                    s.mPoint1 = p1 + a1 * limit_offset;
                    lo -= limit_offset;
                    hi -= limit_offset;
                }
                s.mLimitsMin = lo;
                s.mLimitsMax = hi;
            }
            if (has_spring) {
                s.mLimitsSpringSettings.mMode = ESpringMode::FrequencyAndDamping;
                s.mLimitsSpringSettings.mFrequency = desc->spring_frequency;
                s.mLimitsSpringSettings.mDamping = damp;
            }
            constraint = s.Create(*body_a, *body_b);
            if (constraint != nullptr) {
                ApplySliderMotor(
                    static_cast<SliderConstraint*>(constraint.GetPtr()),
                    desc->motor_target, desc->motor_max_force, motor_pos,
                    desc->spring_frequency, damp, limit_offset);
            }
            break;
        }
        case IJ_JOINT_SWING_TWIST: {
            const Vec3 a1 = SanitizeAxis(desc->axis_a, Vec3::sAxisY());
            const Vec3 a2 = SanitizeAxis(desc->axis_b, Vec3::sAxisY());
            const Vec3 n1 = SanitizeAxis(desc->normal_a, OrthoAxis(a1));
            const Vec3 n2 = SanitizeAxis(desc->normal_b, OrthoAxis(a2));
            auto half = [](float angle) { return std::isfinite(angle) ? std::clamp(angle, 0.0f, JPH_PI) : 0.0f; };

            SwingTwistConstraintSettings s;
            s.mSpace = EConstraintSpace::LocalToBodyCOM;
            s.mPosition1 = p1;
            s.mPosition2 = p2;
            s.mTwistAxis1 = a1;
            s.mPlaneAxis1 = a1.Cross(n1).NormalizedOr(OrthoAxis(a1));
            s.mTwistAxis2 = a2;
            s.mPlaneAxis2 = a2.Cross(n2).NormalizedOr(OrthoAxis(a2));
            s.mPlaneHalfConeAngle = half(desc->swing_bend);
            s.mNormalHalfConeAngle = half(desc->swing_side);
            s.mTwistMinAngle = has_limits ? std::clamp(desc->min_limit, -JPH_PI, JPH_PI) : -JPH_PI;
            s.mTwistMaxAngle = has_limits ? std::clamp(desc->max_limit, s.mTwistMinAngle, JPH_PI) : JPH_PI;
            s.mMaxFrictionTorque = (std::isfinite(desc->friction) && desc->friction > 0.0f) ? desc->friction : 0.0f;
            constraint = s.Create(*body_a, *body_b);
            break;
        }
        default:
            return IJ_INVALID_HANDLE;
    }

    if (constraint == nullptr) return IJ_INVALID_HANDLE;
    w->system.AddConstraint(constraint.GetPtr());
    const bool parts_bodies = ra != nullptr && (desc->flags & IJ_JOINT_FLAG_BODIES_COLLIDE) == 0u;
    if (parts_bodies) PartBodies(*ra, *rb);

    BodyInterface& bi = w->system.GetBodyInterfaceNoLock();
    if (ra && ra->kind != IJ_BODY_STATIC) bi.ActivateBody(ra->body_id);
    if (rb->kind != IJ_BODY_STATIC) bi.ActivateBody(rb->body_id);

    uint32_t handle = 0;
    if (!w->free_joints.empty()) {
        handle = w->free_joints.back();
        w->free_joints.pop_back();
    } else {
        w->joints.emplace_back();
        handle = static_cast<uint32_t>(w->joints.size());
    }

    JointRecord& jr = w->joints[handle - 1];
    jr.alive = true;
    jr.kind = desc->kind;
    jr.fixed_to_world = fixed_to_world;
    jr.parts_bodies = parts_bodies;
    jr.body_a_handle = fixed_to_world ? IJ_INVALID_HANDLE : desc->body_a_handle;
    jr.body_b_handle = desc->body_b_handle;
    jr.spring_frequency = desc->spring_frequency;
    jr.spring_damping = damp;
    jr.limit_offset = limit_offset;
    jr.constraint = constraint;
    ++w->live_joint_count;
    return handle;
}

IJ_API uint32_t ij_joint_update_motor(
    uint32_t world,
    uint32_t joint_handle,
    float    target,
    float    max_force,
    uint32_t position_mode)
{
    auto w = LookupWorld(world);
    if (!w) return 0u;
    JointRecord* jr = w->GetJoint(joint_handle);
    if (!jr || jr->constraint == nullptr) return 0u;

    const bool pos_mode = position_mode != 0u;
    if (jr->kind == IJ_JOINT_HINGE) {
        ApplyHingeMotor(
            static_cast<HingeConstraint*>(jr->constraint.GetPtr()),
            target, max_force, pos_mode,
            jr->spring_frequency, jr->spring_damping, jr->limit_offset);
    } else if (jr->kind == IJ_JOINT_SLIDER) {
        ApplySliderMotor(
            static_cast<SliderConstraint*>(jr->constraint.GetPtr()),
            target, max_force, pos_mode,
            jr->spring_frequency, jr->spring_damping, jr->limit_offset);
    } else {
        return 0u;
    }

    BodyInterface& bi = w->system.GetBodyInterfaceNoLock();
    if (!jr->fixed_to_world) {
        if (BodyRecord* ra = w->GetBody(jr->body_a_handle); ra && ra->kind != IJ_BODY_STATIC) {
            bi.ActivateBody(ra->body_id);
        }
    }
    if (BodyRecord* rb = w->GetBody(jr->body_b_handle); rb && rb->kind != IJ_BODY_STATIC) {
        bi.ActivateBody(rb->body_id);
    }
    return 1u;
}

IJ_API void ij_joint_destroy(uint32_t world, uint32_t joint_handle) {
    auto w = LookupWorld(world);
    if (!w) return;
    RemoveJointLocked(*w, joint_handle);
}

IJ_API uint32_t ij_character_create(
    uint32_t               world,
    const IjCharacterDesc* desc,
    float                  px,
    float                  py,
    float                  pz)
{
    auto w = LookupWorld(world);
    if (!w || !desc || !std::isfinite(px) || !std::isfinite(py) || !std::isfinite(pz)) {
        return IJ_INVALID_HANDLE;
    }

    const float r = std::max(std::isfinite(desc->radius) ? desc->radius : 0.35f, IJ_MIN_SHAPE_DIM);
    const float hh = std::max(std::isfinite(desc->half_height) ? desc->half_height : 0.55f, IJ_MIN_SHAPE_DIM);
    Ref<CapsuleShapeSettings> cap_settings = new CapsuleShapeSettings(hh, r);
    auto shape_res = cap_settings->Create();
    if (!shape_res.IsValid()) return IJ_INVALID_HANDLE;

    const bool is_planar = desc->is_planar != 0u;
    const uint32_t cid = w->next_char_id++;

    CharacterVirtualSettings settings;
    settings.mID = CharacterID(cid);
    settings.mShape = shape_res.Get();
    settings.mUp = Vec3::sAxisY();
    // Accept ground contacts on the lower hemisphere (y <= -hh) of the origin-centered capsule.
    settings.mSupportingVolume = Plane(Vec3::sAxisY(), hh);
    settings.mMaxSlopeAngle = std::isfinite(desc->max_slope_angle) ? desc->max_slope_angle : 0.7853982f;
    settings.mMass = (std::isfinite(desc->mass) && desc->mass > 0.0f) ? desc->mass : 70.0f;
    settings.mMaxStrength = (std::isfinite(desc->max_strength) && desc->max_strength >= 0.0f) ? desc->max_strength : 100.0f;
    settings.mCharacterPadding = 0.02f;
    settings.mPredictiveContactDistance = 0.1f;

    const RVec3 pos(px, py, is_planar ? 0.0f : pz);
    Ref<CharacterVirtual> ch = new CharacterVirtual(&settings, pos, Quat::sIdentity(), desc->entity_raw, &w->system);

    uint32_t handle = 0;
    if (!w->free_characters.empty()) {
        handle = w->free_characters.back();
        w->free_characters.pop_back();
    } else {
        w->characters.emplace_back();
        handle = static_cast<uint32_t>(w->characters.size());
    }

    CharacterRecord& rec = w->characters[handle - 1];
    rec.alive = true;
    rec.char_id = cid;
    rec.entity_raw = desc->entity_raw;
    rec.is_planar = is_planar;
    rec.layer_membership = desc->layer_membership;
    rec.layer_filter = desc->layer_filter;
    rec.default_step_up = std::isfinite(desc->step_up_height) ? std::max(0.0f, desc->step_up_height) : 0.4f;
    rec.default_stick_down = std::isfinite(desc->stick_to_floor_distance) ? std::max(0.0f, desc->stick_to_floor_distance) : 0.5f;
    rec.default_gravity_scale = std::isfinite(desc->gravity_scale) ? desc->gravity_scale : 1.0f;
    rec.has_input = false;
    rec.input = {};
    rec.character = ch;
    ++w->live_char_count;
    return handle;
}

IJ_API void ij_character_destroy(uint32_t world, uint32_t char_handle) {
    auto w = LookupWorld(world);
    if (!w) return;
    CharacterRecord* rec = w->GetCharacter(char_handle);
    if (!rec) return;
    rec->character = nullptr;
    rec->alive = false;
    rec->has_input = false;
    w->free_characters.push_back(char_handle);
    --w->live_char_count;
}

IJ_API void ij_character_prepare(
    uint32_t                world,
    uint32_t                char_handle,
    const IjCharacterInput* input)
{
    auto w = LookupWorld(world);
    if (!w || !input) return;
    CharacterRecord* rec = w->GetCharacter(char_handle);
    if (!rec) return;
    rec->input = *input;
    rec->has_input = true;
}

IJ_API void ij_world_step(uint32_t world, float dt, int32_t collision_steps) {
    auto w = LookupWorld(world);
    if (!w || !std::isfinite(dt) || dt <= 0.0f) return;

    const int steps = std::max(1, static_cast<int>(collision_steps));

    if ((w->step_count == 0 && w->live_body_count > 0) || w->bodies_added_since_opt >= 64u) {
        w->system.OptimizeBroadPhase();
        w->bodies_added_since_opt = 0;
    }

    BodyInterface& bi = w->system.GetBodyInterfaceNoLock();
    for (const BodyRecord& rec : w->bodies) {
        if (!rec.alive || rec.kind != IJ_BODY_DYNAMIC) continue;
        const bool has_override = rec.dyn.override_gravity != 0u;
        const bool has_extra = (rec.dyn.extra_accel[0] != 0.0f) ||
                               (rec.dyn.extra_accel[1] != 0.0f) ||
                               (rec.dyn.extra_accel[2] != 0.0f);
        if (!has_override && !has_extra) continue;

        Vec3 accel = Vec3::sZero();
        if (has_override && IsFinite3(rec.dyn.custom_gravity)) {
            accel += Vec3(rec.dyn.custom_gravity[0], rec.dyn.custom_gravity[1], rec.dyn.custom_gravity[2]);
        }
        if (has_extra && IsFinite3(rec.dyn.extra_accel)) {
            accel += Vec3(rec.dyn.extra_accel[0], rec.dyn.extra_accel[1], rec.dyn.extra_accel[2]);
        }
        if (rec.is_planar) accel.SetZ(0.0f);
        if (accel.LengthSq() > 0.0f && rec.mass > 0.0f) {
            bi.AddForce(rec.body_id, accel * rec.mass);
        }
    }

    w->step_ops.clear();
    w->nodes_since_step = 0;
    w->system.Update(dt, steps, w->temp_alloc.get(), w->job_system.get());
    ProcessStepContacts(*w);

    // Step CharacterVirtual controllers in ascending entity_raw order.
    if (w->live_char_count > 0) {
        std::vector<uint32_t> order;
        order.reserve(w->live_char_count);
        for (uint32_t i = 0; i < w->characters.size(); ++i) {
            if (w->characters[i].alive) order.push_back(i);
        }
        std::sort(order.begin(), order.end(), [&](uint32_t a, uint32_t b) {
            return w->characters[a].entity_raw < w->characters[b].entity_raw;
        });

        ShapeFilter shape_filter;
        for (uint32_t idx : order) {
            CharacterRecord& rec = w->characters[idx];
            CharacterVirtual* ch = rec.character.GetPtr();
            PlanarBpFilter bp_filter(rec.is_planar);
            PlanarObjFilter obj_filter(rec.is_planar);
            CharacterBodyFilter body_filter(rec.entity_raw, rec.layer_membership, rec.layer_filter);

            const bool use_in = rec.has_input;
            const float step_up = (use_in && std::isfinite(rec.input.step_up_height))
                ? std::max(0.0f, rec.input.step_up_height) : rec.default_step_up;
            const float stick_down = (use_in && std::isfinite(rec.input.stick_to_floor_distance))
                ? std::max(0.0f, rec.input.stick_to_floor_distance) : rec.default_stick_down;
            const float g_scale = (use_in && std::isfinite(rec.input.gravity_scale))
                ? rec.input.gravity_scale : rec.default_gravity_scale;

            if (use_in && (rec.input.flags & IJ_CHAR_FLAG_TELEPORT) != 0u && IsFinite3(rec.input.position)) {
                ch->SetPosition(RVec3(rec.input.position[0], rec.input.position[1], rec.is_planar ? 0.0f : rec.input.position[2]));
                ch->SetLinearVelocity(Vec3::sZero());
                rec.volume_vel = Vec3::sZero();
                ch->RefreshContacts(bp_filter, obj_filter, body_filter, shape_filter, *w->temp_alloc);
            }

            const RVec3 start_pos = ch->GetPosition();
            Vec3 eff_gravity = w->gravity * g_scale;
            if (rec.is_planar) eff_gravity.SetZ(0.0f);

            ch->UpdateGroundVelocity();
            Vec3 desired = Vec3::sZero();
            if (use_in && IsFinite3(rec.input.desired_vel)) {
                desired = Vec3(rec.input.desired_vel[0], rec.input.desired_vel[1], rec.is_planar ? 0.0f : rec.input.desired_vel[2]);
            }

            // Volume acceleration integrates like gravity: vertical into the character's own velocity,
            // horizontal into volume_vel, which drag decays and which resets once no volume applies.
            Vec3 extra = Vec3::sZero();
            if (use_in && IsFinite3(rec.input.extra_accel)) {
                extra = Vec3(rec.input.extra_accel[0], rec.input.extra_accel[1], rec.is_planar ? 0.0f : rec.input.extra_accel[2]);
            }
            const float drag = (use_in && std::isfinite(rec.input.drag)) ? std::max(0.0f, rec.input.drag) : 0.0f;
            const float decay = ExpDown(-drag * dt);
            if (extra.IsNearZero(0.0f) && drag == 0.0f) {
                rec.volume_vel = Vec3::sZero();
            } else {
                rec.volume_vel = (rec.volume_vel + Vec3(extra.GetX(), 0.0f, extra.GetZ()) * dt) * decay;
            }
            const float vertical_accel = eff_gravity.GetY() + extra.GetY();
            const bool lifted = extra.GetY() != 0.0f && vertical_accel > 0.0f;

            const bool want_jump = use_in && ((rec.input.flags & IJ_CHAR_FLAG_JUMP) != 0u);
            const auto gs = ch->GetGroundState();
            const Vec3 cur_vel = ch->GetLinearVelocity();
            Vec3 new_vel = desired;
            if (want_jump) {
                new_vel.SetY(desired.GetY());
            } else if (gs == CharacterBase::EGroundState::OnGround && !lifted) {
                const Vec3 gvel = ch->GetGroundVelocity();
                new_vel.SetX(desired.GetX() + gvel.GetX());
                new_vel.SetZ(rec.is_planar ? 0.0f : (desired.GetZ() + gvel.GetZ()));
                new_vel.SetY(gvel.GetY());
            } else {
                new_vel.SetY((cur_vel.GetY() + vertical_accel * dt) * decay);
            }
            new_vel.SetX(new_vel.GetX() + rec.volume_vel.GetX());
            new_vel.SetZ(new_vel.GetZ() + rec.volume_vel.GetZ());
            if (rec.is_planar) new_vel.SetZ(0.0f);
            ch->SetLinearVelocity(new_vel);

            CharacterVirtual::ExtendedUpdateSettings ext{};
            ext.mStickToFloorStepDown = (want_jump || lifted) ? Vec3::sZero() : Vec3(0.0f, -stick_down, 0.0f);
            ext.mWalkStairsStepUp = Vec3(0.0f, step_up, 0.0f);
            ch->ExtendedUpdate(dt, eff_gravity, ext, bp_filter, obj_filter, body_filter, shape_filter, *w->temp_alloc);

            if (rec.is_planar) {
                const RVec3 p = ch->GetPosition();
                if (p.GetZ() != 0.0f) ch->SetPosition(RVec3(p.GetX(), p.GetY(), 0.0f));
                Vec3 v = ch->GetLinearVelocity();
                if (v.GetZ() != 0.0f) {
                    v.SetZ(0.0f);
                    ch->SetLinearVelocity(v);
                }
            }

            // Collision does not clip the velocity the character is fed, so drop the volume velocity pressing
            // into a blocking contact (too steep, or vertical/overhanging even when slopes are unlimited) that
            // cannot move; otherwise a wall lets it bank without bound. The part along the wall and up walkable
            // slopes is kept, and wind keeps driving a character that pushes a dynamic body or another character.
            for (const CharacterContact& c : ch->GetActiveContacts()) {
                if (!c.mHadCollision || c.mIsSensorB || c.mWasDiscarded) continue;
                if (!c.mCharacterIDB.IsInvalid() || c.mMotionTypeB == EMotionType::Dynamic) continue;
                if (!ch->IsSlopeTooSteep(c.mSurfaceNormal) && c.mSurfaceNormal.Dot(ch->GetUp()) > 1.0e-3f) continue;
                const Vec3 n_h(c.mContactNormal.GetX(), 0.0f, c.mContactNormal.GetZ());
                const float n_len_sq = n_h.LengthSq();
                if (n_len_sq < 1.0e-6f) continue;
                const float into = rec.volume_vel.Dot(n_h);
                if (into < 0.0f) rec.volume_vel -= n_h * (into / n_len_sq);
            }
            if (dt > 0.0f) {
                const Vec3 realized = Vec3(ch->GetPosition() - start_pos) / dt;
                if (lifted) {
                    Vec3 v = ch->GetLinearVelocity();
                    if (v.GetY() > realized.GetY()) {
                        v.SetY(realized.GetY());
                        ch->SetLinearVelocity(v);
                    }
                }
            }

            if (rec.has_input) {
                rec.input.flags &= ~(IJ_CHAR_FLAG_JUMP | IJ_CHAR_FLAG_TELEPORT);
            }
        }
    }

    // Build deterministic post-step active/just-slept/dirty handle list in O(active).
    for (uint32_t h : w->step_report_handles) {
        if (BodyRecord* rec = w->GetBody(h)) rec->report_this_step = false;
    }
    w->step_report_handles.clear();

    auto mark_report = [&](uint32_t h) {
        BodyRecord* rec = w->GetBody(h);
        if (rec && !rec->report_this_step) {
            rec->report_this_step = true;
            w->step_report_handles.push_back(h);
        }
    };

    for (uint32_t h : w->prev_active_handles) {
        if (BodyRecord* rec = w->GetBody(h)) {
            rec->was_active = false;
            mark_report(h);
        }
    }
    w->prev_active_handles.clear();

    for (uint32_t h : w->dirty_handles) {
        if (BodyRecord* rec = w->GetBody(h)) {
            rec->dirty = false;
            mark_report(h);
        }
    }
    w->dirty_handles.clear();

    w->jolt_active_ids.clear();
    w->system.GetActiveBodies(EBodyType::RigidBody, w->jolt_active_ids);
    for (BodyID id : w->jolt_active_ids) {
        const uint32_t h = id.GetIndex() + 1u;
        BodyRecord* rec = w->GetBody(h);
        if (rec && rec->body_id == id) {
            rec->was_active = true;
            w->prev_active_handles.push_back(h);
            mark_report(h);
        }
    }

    ++w->step_count;
}

IJ_API uint32_t ij_world_capture(uint32_t world, uint32_t image) {
    auto w = LookupWorld(world);
    if (!w || image > w->images.size()) return 0u;
    if (image == 0u) {
        const auto free = std::find(w->images.begin(), w->images.end(), nullptr);
        image = static_cast<uint32_t>(free - w->images.begin()) + 1u;
        if (free == w->images.end()) w->images.emplace_back();
        w->images[image - 1u] = std::make_unique<WorldImage>();
    }
    if (!w->images[image - 1u]) return 0u;
    CaptureWorld(*w, *w->images[image - 1u]);
    return image;
}

IJ_API uint32_t ij_world_go_back(uint32_t world, uint32_t image) {
    auto w = LookupWorld(world);
    if (!w || image == 0u || image > w->images.size() || !w->images[image - 1u]) return 0u;
    return GoBackTo(*w, *w->images[image - 1u]) ? 1u : 0u;
}

IJ_API void ij_world_drop_image(uint32_t world, uint32_t image) {
    auto w = LookupWorld(world);
    if (w && image != 0u && image <= w->images.size()) w->images[image - 1u] = nullptr;
}

IJ_API uint32_t ij_world_copy_active_states(
    uint32_t     world,
    IjBodyState* out_buf,
    uint32_t     capacity)
{
    auto w = LookupWorld(world);
    if (!w) return 0u;

    std::vector<uint32_t> handles;
    handles.reserve(w->step_report_handles.size() + w->dirty_handles.size());
    for (uint32_t h : w->step_report_handles) {
        if (BodyRecord* rec = w->GetBody(h); rec && rec->report_this_step) {
            handles.push_back(h);
        }
    }
    for (uint32_t h : w->dirty_handles) {
        if (BodyRecord* rec = w->GetBody(h); rec && rec->dirty && !rec->report_this_step) {
            handles.push_back(h);
        }
    }

    std::sort(handles.begin(), handles.end(), [&](uint32_t a, uint32_t b) {
        return w->bodies[a - 1].entity_raw < w->bodies[b - 1].entity_raw;
    });
    handles.erase(std::unique(handles.begin(), handles.end()), handles.end());

    const uint32_t total = static_cast<uint32_t>(handles.size());
    if (out_buf && capacity > 0) {
        const uint32_t n = std::min(total, capacity);
        for (uint32_t i = 0; i < n; ++i) {
            FillBodyState(*w, w->bodies[handles[i] - 1], out_buf[i]);
        }
    }
    return total;
}

IJ_API uint32_t ij_world_copy_all_states(
    uint32_t     world,
    IjBodyState* out_buf,
    uint32_t     capacity)
{
    auto w = LookupWorld(world);
    if (!w) return 0u;

    std::vector<uint32_t> handles;
    handles.reserve(w->live_body_count);
    for (uint32_t i = 0; i < w->bodies.size(); ++i) {
        if (w->bodies[i].alive) handles.push_back(i + 1u);
    }
    std::sort(handles.begin(), handles.end(), [&](uint32_t a, uint32_t b) {
        return w->bodies[a - 1].entity_raw < w->bodies[b - 1].entity_raw;
    });

    const uint32_t total = static_cast<uint32_t>(handles.size());
    if (out_buf && capacity > 0) {
        const uint32_t n = std::min(total, capacity);
        for (uint32_t i = 0; i < n; ++i) {
            FillBodyState(*w, w->bodies[handles[i] - 1], out_buf[i]);
        }
    }
    return total;
}

IJ_API uint32_t ij_world_copy_character_results(
    uint32_t           world,
    IjCharacterResult* out_buf,
    uint32_t           capacity)
{
    auto w = LookupWorld(world);
    if (!w) return 0u;

    std::vector<uint32_t> order;
    order.reserve(w->live_char_count);
    for (uint32_t i = 0; i < w->characters.size(); ++i) {
        if (w->characters[i].alive) order.push_back(i);
    }
    std::sort(order.begin(), order.end(), [&](uint32_t a, uint32_t b) {
        return w->characters[a].entity_raw < w->characters[b].entity_raw;
    });

    const uint32_t total = static_cast<uint32_t>(order.size());
    if (out_buf && capacity > 0) {
        const uint32_t n = std::min(total, capacity);
        for (uint32_t i = 0; i < n; ++i) {
            const CharacterRecord& rec = w->characters[order[i]];
            const CharacterVirtual* ch = rec.character.GetPtr();
            const RVec3 pos = ch->GetPosition();
            const Vec3 vel = ch->GetLinearVelocity();
            const Vec3 gn = ch->GetGroundNormal();
            const Vec3 gv = ch->GetGroundVelocity();

            IjCharacterResult& dst = out_buf[i];
            dst.entity_raw = rec.entity_raw;
            dst.is_planar = rec.is_planar ? 1u : 0u;
            dst.ground_state = MapGroundState(ch->GetGroundState());
            dst.position[0] = static_cast<float>(pos.GetX());
            dst.position[1] = static_cast<float>(pos.GetY());
            dst.position[2] = rec.is_planar ? 0.0f : static_cast<float>(pos.GetZ());
            dst.velocity[0] = vel.GetX();
            dst.velocity[1] = vel.GetY();
            dst.velocity[2] = rec.is_planar ? 0.0f : vel.GetZ();
            dst.ground_normal[0] = gn.GetX();
            dst.ground_normal[1] = gn.GetY();
            dst.ground_normal[2] = rec.is_planar ? 0.0f : gn.GetZ();
            dst.ground_velocity[0] = gv.GetX();
            dst.ground_velocity[1] = gv.GetY();
            dst.ground_velocity[2] = rec.is_planar ? 0.0f : gv.GetZ();
        }
    }
    return total;
}

IJ_API void ij_world_get_event_counts(
    uint32_t  world,
    uint32_t* out_started,
    uint32_t* out_ended)
{
    auto w = LookupWorld(world);
    if (out_started) *out_started = w ? static_cast<uint32_t>(w->pending_started.size()) : 0u;
    if (out_ended)   *out_ended   = w ? static_cast<uint32_t>(w->pending_ended.size())   : 0u;
}

IJ_API void ij_world_drain_events(
    uint32_t           world,
    IjContactEvent*    out_started,
    uint32_t           cap_started,
    IjContactEndEvent* out_ended,
    uint32_t           cap_ended)
{
    auto w = LookupWorld(world);
    if (!w) return;

    std::stable_sort(w->pending_started.begin(), w->pending_started.end(),
        [](const IjContactEvent& x, const IjContactEvent& y) {
            return (x.a_raw != y.a_raw) ? (x.a_raw < y.a_raw) : (x.b_raw < y.b_raw);
        });
    std::stable_sort(w->pending_ended.begin(), w->pending_ended.end(),
        [](const IjContactEndEvent& x, const IjContactEndEvent& y) {
            return (x.a_raw != y.a_raw) ? (x.a_raw < y.a_raw) : (x.b_raw < y.b_raw);
        });

    const uint32_t ns = static_cast<uint32_t>(w->pending_started.size());
    const uint32_t cs = (out_started && cap_started > 0) ? std::min(ns, cap_started) : 0u;
    if (cs > 0) std::memcpy(out_started, w->pending_started.data(), cs * sizeof(IjContactEvent));
    if (ns > cs) w->dropped_events += (ns - cs);
    w->pending_started.clear();

    const uint32_t ne = static_cast<uint32_t>(w->pending_ended.size());
    const uint32_t ce = (out_ended && cap_ended > 0) ? std::min(ne, cap_ended) : 0u;
    if (ce > 0) std::memcpy(out_ended, w->pending_ended.data(), ce * sizeof(IjContactEndEvent));
    if (ne > ce) w->dropped_events += (ne - ce);
    w->pending_ended.clear();
}

IJ_API uint32_t ij_world_get_stats(uint32_t world, IjWorldStats* out_stats) {
    auto w = LookupWorld(world);
    if (!w || !out_stats) return 0u;
    out_stats->heap_bytes = g_jolt_heap_bytes.load(std::memory_order_relaxed);
    out_stats->bodies = w->live_body_count;
    out_stats->active_bodies = w->system.GetNumActiveBodies(EBodyType::RigidBody);
    out_stats->contacts = static_cast<uint32_t>(w->active_contacts.size());
    out_stats->dropped_events = w->dropped_events;
    out_stats->is_multithread = w->is_multithread ? 1u : 0u;
    out_stats->worker_threads = w->worker_threads;
    out_stats->characters = w->live_char_count;
    out_stats->joints = w->live_joint_count;
    return 1u;
}

IJ_API uint32_t ij_query_raycast(
    uint32_t          world,
    const IjRayQuery* q,
    const uint64_t*   exclude_entities,
    uint32_t          exclude_count,
    IjQueryHit*       out_hits,
    uint32_t          capacity)
{
    auto w = LookupWorld(world);
    if (!w || !q) return 0u;
    const bool include_sensors = q->exclude_sensors == 0u;
    if (q->nearest_only != 0u) {
        IjQueryHit* dst = (out_hits && capacity > 0u) ? &out_hits[0] : nullptr;
        return ExecuteRaycastNearest(
            *w, q->origin, q->direction, q->max_distance, q->is_planar != 0u,
            q->mask, include_sensors, exclude_entities, exclude_count, dst) ? 1u : 0u;
    }

    if (q->mask == 0u || !IsFinite3(q->origin) || !IsFinite3(q->direction)) return 0u;
    if (!std::isfinite(q->max_distance) || q->max_distance <= 0.0f) return 0u;

    const bool is_planar = q->is_planar != 0u;
    const Vec3 origin(q->origin[0], q->origin[1], is_planar ? 0.0f : q->origin[2]);
    Vec3 dir(q->direction[0], q->direction[1], is_planar ? 0.0f : q->direction[2]);
    const float len_sq = dir.LengthSq();
    if (len_sq <= 1e-16f) return 0u;
    const Vec3 unit_dir = dir / std::sqrt(len_sq);

    const RRayCast ray(RVec3(origin), unit_dir * q->max_distance);
    RayCastSettings settings;
    settings.mBackFaceModeTriangles = EBackFaceMode::IgnoreBackFaces;
    settings.mBackFaceModeConvex = EBackFaceMode::IgnoreBackFaces;
    settings.mTreatConvexAsSolid = true;

    IJ_THREAD_LOCAL std::vector<IjQueryHit> tls_ray_hits;
    tls_ray_hits.clear();
    DeterministicRayCollector collector(
        w->system.GetBodyLockInterfaceNoLock(), origin, unit_dir, q->max_distance, is_planar, false, &tls_ray_hits);
    PlanarBpFilter bp_filter(is_planar);
    PlanarObjFilter obj_filter(is_planar);
    QueryBodyFilter body_filter(q->mask, exclude_entities, exclude_count, include_sensors);
    ShapeFilter shape_filter;

    w->system.GetNarrowPhaseQueryNoLock().CastRay(ray, settings, collector, bp_filter, obj_filter, body_filter, shape_filter);

    std::sort(tls_ray_hits.begin(), tls_ray_hits.end(), CompareHitOrder);
    const uint32_t total = static_cast<uint32_t>(tls_ray_hits.size());
    if (out_hits && capacity > 0 && total > 0) {
        const uint32_t n = std::min(total, capacity);
        std::memcpy(out_hits, tls_ray_hits.data(), n * sizeof(IjQueryHit));
    }
    TrimScratchVector(tls_ray_hits);
    return total;
}

IJ_API uint32_t ij_query_shape_cast(
    uint32_t                world,
    const IjShapeCastQuery* q,
    const float*            hull_verts,
    uint32_t                hull_vert_count,
    const uint64_t*         exclude_entities,
    uint32_t                exclude_count,
    IjQueryHit*             out_hit)
{
    auto w = LookupWorld(world);
    if (!w || !q) return 0u;
    return ExecuteShapeCast(
        *w, q->shape_kind, q->is_planar != 0u, q->half_extents, q->radius, q->half_height,
        hull_verts, hull_vert_count, q->position, q->rotation, q->direction, q->max_distance,
        q->mask, q->exclude_sensors == 0u, exclude_entities, exclude_count, out_hit) ? 1u : 0u;
}

IJ_API uint32_t ij_query_overlap_shape(
    uint32_t                   world,
    const IjOverlapShapeQuery* q,
    const float*               hull_verts,
    uint32_t                   hull_vert_count,
    const uint64_t*            exclude_entities,
    uint32_t                   exclude_count,
    uint64_t*                  out_entities,
    uint32_t                   capacity)
{
    auto w = LookupWorld(world);
    if (!w || !q) return 0u;
    IJ_THREAD_LOCAL std::vector<uint64_t> entities;
    const uint32_t total = CollectOverlapShape(
        *w, q->shape_kind, q->is_planar != 0u, q->half_extents, q->radius, q->half_height,
        hull_verts, hull_vert_count, q->position, q->rotation,
        q->mask, q->exclude_sensors == 0u, exclude_entities, exclude_count, entities);
    if (out_entities && capacity > 0u && total > 0u) {
        const uint32_t n = std::min(total, capacity);
        std::memcpy(out_entities, entities.data(), n * sizeof(uint64_t));
    }
    TrimScratchVector(entities);
    return total;
}

IJ_API uint32_t ij_query_overlap_point(
    uint32_t        world,
    float           px,
    float           py,
    float           pz,
    uint32_t        is_planar,
    uint32_t        mask,
    uint32_t        include_sensors,
    const uint64_t* exclude_entities,
    uint32_t        exclude_count,
    uint64_t*       out_entities,
    uint32_t        capacity)
{
    auto w = LookupWorld(world);
    if (!w || !std::isfinite(px) || !std::isfinite(py) || !std::isfinite(pz)) return 0u;

    const bool planar = is_planar != 0u;
    const RVec3 pt(px, py, planar ? 0.0f : pz);
    IJ_THREAD_LOCAL std::vector<uint64_t> entities;
    entities.clear();
    OverlapPointEntityCollector collector(w->system.GetBodyLockInterfaceNoLock(), entities);
    PlanarBpFilter bp_filter(planar);
    PlanarObjFilter obj_filter(planar);
    QueryBodyFilter body_filter(mask, exclude_entities, exclude_count, include_sensors != 0u);
    ShapeFilter shape_filter;

    w->system.GetNarrowPhaseQueryNoLock().CollidePoint(pt, collector, bp_filter, obj_filter, body_filter, shape_filter);
    const uint32_t total = WriteSortedUniqueEntities(entities, out_entities, capacity);
    TrimScratchVector(entities);
    return total;
}

IJ_API uint32_t ij_query_raycast_batch(
    uint32_t                world,
    const IjRaycastRequest* reqs,
    uint32_t                count,
    IjQueryHit*             out_hits,
    uint8_t*                out_hit_flags)
{
    if (count == 0u || !reqs || !out_hits || !out_hit_flags) return 0u;
    auto w = LookupWorld(world);
    if (!w) {
        std::memset(out_hit_flags, 0, count);
        return 0u;
    }

    uint32_t hit_count = 0u;
    for (uint32_t i = 0; i < count; ++i) {
        const IjRaycastRequest& r = reqs[i];
        if (ExecuteRaycastNearest(
                *w, r.origin, r.dir, r.max_distance, r.is_planar != 0u,
                r.layer_mask, r.include_sensors != 0u, nullptr, 0u, &out_hits[i])) {
            out_hit_flags[i] = 1u;
            ++hit_count;
        } else {
            out_hit_flags[i] = 0u;
            out_hits[i] = {};
        }
    }
    return hit_count;
}

IJ_API uint32_t ij_query_shape_cast_batch(
    uint32_t                  world,
    const IjShapeCastRequest* reqs,
    uint32_t                  count,
    IjQueryHit*               out_hits,
    uint8_t*                  out_hit_flags)
{
    if (count == 0u || !reqs || !out_hits || !out_hit_flags) return 0u;
    auto w = LookupWorld(world);
    if (!w) {
        std::memset(out_hit_flags, 0, count);
        return 0u;
    }

    uint32_t hit_count = 0u;
    for (uint32_t i = 0; i < count; ++i) {
        const IjShapeCastRequest& r = reqs[i];
        if (ExecuteShapeCast(
                *w, r.shape.kind, r.is_planar != 0u, r.shape.half_extents, r.shape.radius, r.shape.half_height,
                nullptr, 0u, r.pos, r.rot, r.dir, r.max_distance,
                r.layer_mask, r.include_sensors != 0u, nullptr, 0u, &out_hits[i])) {
            out_hit_flags[i] = 1u;
            ++hit_count;
        } else {
            out_hit_flags[i] = 0u;
            out_hits[i] = {};
        }
    }
    return hit_count;
}

IJ_API uint32_t ij_query_overlap_shape_batch(
    uint32_t                     world,
    const IjOverlapShapeRequest* reqs,
    uint32_t                     count,
    uint64_t*                    out_entities,
    uint32_t                     entity_cap,
    uint32_t*                    out_offsets,
    uint32_t*                    out_counts)
{
    if (count == 0u) return 0u;
    auto w = LookupWorld(world);
    if (!w || !reqs) {
        if (out_offsets) std::memset(out_offsets, 0, static_cast<size_t>(count) * sizeof(uint32_t));
        if (out_counts)  std::memset(out_counts,  0, static_cast<size_t>(count) * sizeof(uint32_t));
        return 0u;
    }

    const uint32_t eff_cap = out_entities ? entity_cap : 0u;
    IJ_THREAD_LOCAL std::vector<uint64_t> entities;
    uint32_t total = 0u;
    uint32_t written = 0u;
    for (uint32_t i = 0; i < count; ++i) {
        const IjOverlapShapeRequest& r = reqs[i];
        const uint32_t n = CollectOverlapShape(
            *w, r.shape.kind, r.is_planar != 0u, r.shape.half_extents, r.shape.radius, r.shape.half_height,
            nullptr, 0u, r.pos, r.rot,
            r.layer_mask, r.include_sensors != 0u, nullptr, 0u, entities);
        if (out_offsets) out_offsets[i] = total;
        if (out_counts)  out_counts[i]  = n;
        if (n > 0u && written < eff_cap) {
            const uint32_t copy_n = std::min(n, eff_cap - written);
            std::memcpy(out_entities + written, entities.data(), copy_n * sizeof(uint64_t));
            written += copy_n;
        }
        total += n;
    }
    TrimScratchVector(entities);
    return total;
}

} // extern "C"

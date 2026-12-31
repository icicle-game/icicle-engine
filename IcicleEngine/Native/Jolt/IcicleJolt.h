#ifndef ICICLE_JOLT_H
#define ICICLE_JOLT_H

#include <stdint.h>

#if defined(_WIN32)
#  define IJ_API __declspec(dllexport)
#else
#  define IJ_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define IJ_ABI_VERSION        8u
#define IJ_INVALID_HANDLE     0xFFFFFFFFu
#define IJ_ALL_LAYERS         0xFFFFFFFFu
#define IJ_PLANAR_HALF_DEPTH  0.5f
#define IJ_MIN_SHAPE_DIM      1e-4f

enum IjBodyKind {
    IJ_BODY_STATIC    = 0u,
    IJ_BODY_DYNAMIC   = 1u,
    IJ_BODY_KINEMATIC = 2u
};

enum IjBodyFlags {
    IJ_BODY_FLAG_NONE      = 0u,
    IJ_BODY_FLAG_CAN_SLEEP = 1u,
    IJ_BODY_FLAG_CCD       = 2u
};

enum IjColliderFlags {
    IJ_COLLIDER_FLAG_NONE   = 0u,
    IJ_COLLIDER_FLAG_SENSOR = 1u,
    IJ_COLLIDER_FLAG_EVENTS = 2u
};

enum IjShape3DKind {
    IJ_SHAPE3D_BOX         = 0u,
    IJ_SHAPE3D_SPHERE      = 1u,
    IJ_SHAPE3D_CAPSULE     = 2u,
    IJ_SHAPE3D_CYLINDER    = 3u,
    IJ_SHAPE3D_CONVEX_HULL = 4u,
    IJ_SHAPE3D_HEIGHT_FIELD = 5u  /* only for static bodies, see ij_body_create */
};

enum IjShape2DKind {
    IJ_SHAPE2D_CIRCLE  = 0u,
    IJ_SHAPE2D_BOX     = 1u,
    IJ_SHAPE2D_CAPSULE = 2u,
    IJ_SHAPE2D_POLYGON = 3u
};

enum IjJointKind {
    IJ_JOINT_FIXED    = 0u,
    IJ_JOINT_POINT    = 1u,
    IJ_JOINT_DISTANCE = 2u,
    IJ_JOINT_HINGE    = 3u,
    IJ_JOINT_SLIDER   = 4u,
    IJ_JOINT_SWING_TWIST = 5u  /* a shoulder or a knee: limits are those of the twist, in radians */
};

enum IjJointFlags {
    IJ_JOINT_FLAG_NONE           = 0u,
    IJ_JOINT_FLAG_MOTOR_POSITION = 1u,
    IJ_JOINT_FLAG_FIXED_TO_WORLD = 2u,
    IJ_JOINT_FLAG_BODIES_COLLIDE = 4u   /* without it the joined bodies do not collide with each other */
};

enum IjGroundState {
    IJ_GROUND_IN_AIR          = 0u,
    IJ_GROUND_ON_GROUND       = 1u,
    IJ_GROUND_ON_STEEP_GROUND = 2u,
    IJ_GROUND_NOT_SUPPORTED   = 3u
};

enum IjCharacterFlags {
    IJ_CHAR_FLAG_NONE     = 0u,
    IJ_CHAR_FLAG_JUMP     = 1u,
    IJ_CHAR_FLAG_TELEPORT = 2u
};

/* All structs use fixed-width scalars and explicit padding so 32-bit wasm32
   and 64-bit native ABIs share identical byte sizes and field offsets. */

typedef struct IjDynamicProps {
    float    gravity_scale;     /* offset 0 */
    float    linear_damping;    /* offset 4 */
    float    angular_damping;   /* offset 8 */
    uint32_t override_gravity;  /* offset 12 */
    float    custom_gravity[3]; /* offset 16 */
    float    extra_accel[3];    /* offset 28 */
} IjDynamicProps;               /* size 40 */

typedef struct IjBodyDesc {
    uint64_t       entity_raw;          /* offset 0 */
    uint32_t       kind;                /* offset 8 */
    uint32_t       is_planar;           /* offset 12 */
    uint32_t       body_flags;          /* offset 16 */
    uint32_t       collider_flags;      /* offset 20 */
    uint32_t       layer_membership;    /* offset 24 */
    uint32_t       layer_filter;        /* offset 28 */
    uint32_t       shape_kind;          /* offset 32 */
    float          mass;                /* offset 36 (>0 overrides mass; <=0 uses density) */
    float          friction;            /* offset 40 */
    float          restitution;         /* offset 44 */
    float          density;             /* offset 48 */
    float          position[3];         /* offset 52 */
    float          rotation[4];         /* offset 64 (qx, qy, qz, qw) */
    float          linear_velocity[3];  /* offset 80 */
    float          angular_velocity[3]; /* offset 92 */
    float          half_extents[3];     /* offset 104 */
    float          radius;              /* offset 116 */
    float          half_height;         /* offset 120 */
    uint32_t       _pad0;               /* offset 124 */
    IjDynamicProps dynamic;             /* offset 128 */
} IjBodyDesc;                           /* size 168 */

typedef struct IjBodyState {
    uint64_t entity_raw;          /* offset 0 */
    uint32_t handle;              /* offset 8 */
    uint32_t is_planar;           /* offset 12 */
    uint32_t kind;                /* offset 16 */
    uint32_t sleeping;            /* offset 20 */
    float    mass;                /* offset 24 (0 for static/kinematic) */
    float    position[3];         /* offset 28 */
    float    rotation[4];         /* offset 40 (qx, qy, qz, qw) */
    float    linear_velocity[3];  /* offset 56 */
    float    angular_velocity[3]; /* offset 68 */
} IjBodyState;                    /* size 80 */

typedef struct IjJointDesc {
    uint32_t kind;             /* offset 0 */
    uint32_t flags;            /* offset 4 */
    uint32_t body_a_handle;    /* offset 8 (ignored when FIXED_TO_WORLD) */
    uint32_t body_b_handle;    /* offset 12 */
    float    anchor_a[3];      /* offset 16 (world space if FIXED_TO_WORLD) */
    float    anchor_b[3];      /* offset 28 */
    float    axis_a[3];        /* offset 40 */
    float    axis_b[3];        /* offset 52 */
    float    min_limit;        /* offset 64 (active when min_limit <= max_limit) */
    float    max_limit;        /* offset 68 */
    float    motor_target;     /* offset 72 */
    float    motor_max_force;  /* offset 76 */
    float    spring_frequency; /* offset 80 */
    float    spring_damping;   /* offset 84 */
    /* The rest only for SWING_TWIST, whose axis_a and axis_b are the twist axes. */
    float    normal_a[3];      /* offset 88 (bend axis, square to axis_a) */
    float    normal_b[3];      /* offset 100 (bend axis, square to axis_b) */
    float    swing_bend;       /* offset 112 (half angle about the bend axis, radians) */
    float    swing_side;       /* offset 116 (half angle to the sides, radians) */
    float    friction;         /* offset 120 (torque that slows the joint, N m) */
    uint32_t _pad0;            /* offset 124 */
} IjJointDesc;                 /* size 128 */

typedef struct IjCharacterDesc {
    uint64_t entity_raw;              /* offset 0 */
    uint32_t is_planar;               /* offset 8 */
    uint32_t layer_membership;        /* offset 12 */
    uint32_t layer_filter;            /* offset 16 */
    float    radius;                  /* offset 20 */
    float    half_height;             /* offset 24 */
    float    max_slope_angle;         /* offset 28 */
    float    step_up_height;          /* offset 32 */
    float    stick_to_floor_distance; /* offset 36 */
    float    mass;                    /* offset 40 */
    float    max_strength;            /* offset 44 */
    float    gravity_scale;           /* offset 48 */
    uint32_t _pad0;                   /* offset 52 */
} IjCharacterDesc;                    /* size 56 */

typedef struct IjCharacterInput {
    float    position[3];             /* offset 0 (used on TELEPORT) */
    float    desired_vel[3];          /* offset 12 */
    uint32_t flags;                   /* offset 24 */
    float    step_up_height;          /* offset 28 */
    float    stick_to_floor_distance; /* offset 32 */
    float    gravity_scale;           /* offset 36 */
    float    extra_accel[3];          /* offset 40 (PhysicsVolume force + buoyancy) */
    float    drag;                    /* offset 52 (PhysicsVolume linear drag) */
} IjCharacterInput;                   /* size 56 */

typedef struct IjCharacterResult {
    uint64_t entity_raw;         /* offset 0 */
    uint32_t is_planar;          /* offset 8 */
    uint32_t ground_state;       /* offset 12 */
    float    position[3];        /* offset 16 */
    float    velocity[3];        /* offset 28 */
    float    ground_normal[3];   /* offset 40 */
    float    ground_velocity[3]; /* offset 52 */
} IjCharacterResult;             /* size 64 */

typedef struct IjContactEvent {
    uint64_t a_raw;      /* offset 0 (always a_raw < b_raw) */
    uint64_t b_raw;      /* offset 8 */
    uint64_t sensor_raw; /* offset 16 */
    uint64_t other_raw;  /* offset 24 */
    float    point[3];   /* offset 32 */
    float    normal[3];  /* offset 44 (points A -> B) */
    uint32_t flags;      /* offset 56 */
    uint32_t _pad0;      /* offset 60 */
} IjContactEvent;        /* size 64 */

typedef struct IjContactEndEvent {
    uint64_t a_raw;      /* offset 0 */
    uint64_t b_raw;      /* offset 8 */
    uint64_t sensor_raw; /* offset 16 */
    uint64_t other_raw;  /* offset 24 */
    uint32_t flags;      /* offset 32 */
    uint32_t _pad0;      /* offset 36 */
} IjContactEndEvent;     /* size 40 */

typedef struct IjWorldStats {
    uint64_t heap_bytes;     /* offset 0 */
    uint32_t bodies;         /* offset 8 */
    uint32_t active_bodies;  /* offset 12 */
    uint32_t contacts;       /* offset 16 */
    uint32_t dropped_events; /* offset 20 */
    uint32_t is_multithread; /* offset 24 */
    uint32_t worker_threads; /* offset 28 */
    uint32_t characters;     /* offset 32 */
    uint32_t joints;         /* offset 36 */
} IjWorldStats;              /* size 40 */

typedef struct IjRayQuery {
    float    origin[3];       /* offset 0 */
    float    direction[3];    /* offset 12 */
    float    max_distance;    /* offset 24 */
    uint32_t is_planar;       /* offset 28 */
    uint32_t mask;            /* offset 32 */
    uint32_t nearest_only;    /* offset 36 */
    uint32_t exclude_sensors; /* offset 40 (0 = include sensors, non-zero = exclude) */
} IjRayQuery;                 /* size 44 */

typedef struct IjShapeCastQuery {
    uint32_t shape_kind;      /* offset 0 */
    uint32_t is_planar;       /* offset 4 */
    uint32_t mask;            /* offset 8 */
    float    half_extents[3]; /* offset 12 */
    float    radius;          /* offset 24 */
    float    half_height;     /* offset 28 */
    float    position[3];     /* offset 32 */
    float    rotation[4];     /* offset 44 (qx, qy, qz, qw) */
    float    direction[3];    /* offset 60 */
    float    max_distance;    /* offset 72 */
    uint32_t exclude_sensors; /* offset 76 (0 = include sensors, non-zero = exclude) */
} IjShapeCastQuery;           /* size 80 */

typedef struct IjOverlapShapeQuery {
    uint32_t shape_kind;      /* offset 0 */
    uint32_t is_planar;       /* offset 4 */
    uint32_t mask;            /* offset 8 */
    float    half_extents[3]; /* offset 12 */
    float    radius;          /* offset 24 */
    float    half_height;     /* offset 28 */
    float    position[3];     /* offset 32 */
    float    rotation[4];     /* offset 44 (qx, qy, qz, qw) */
    uint32_t exclude_sensors; /* offset 60 (0 = include sensors, non-zero = exclude) */
} IjOverlapShapeQuery;        /* size 64 */

typedef struct IjQueryHit {
    uint64_t entity_raw; /* offset 0 */
    float    distance;   /* offset 8 */
    float    point[3];   /* offset 12 */
    float    normal[3];  /* offset 24 */
    uint32_t _pad0;      /* offset 36 */
} IjQueryHit;            /* size 40 */

typedef struct IjShapeDesc {
    uint32_t kind;            /* offset 0 */
    float    half_extents[3]; /* offset 4 */
    float    radius;          /* offset 16 */
    float    half_height;     /* offset 20 */
} IjShapeDesc;                /* size 24 */

typedef struct IjRaycastRequest {
    float    origin[3];       /* offset 0 */
    float    dir[3];          /* offset 12 */
    float    max_distance;    /* offset 24 */
    uint32_t layer_mask;      /* offset 28 */
    uint8_t  include_sensors; /* offset 32 */
    uint8_t  is_planar;       /* offset 33 */
    uint8_t  _pad[2];         /* offset 34 */
} IjRaycastRequest;           /* size 36 */

typedef struct IjShapeCastRequest {
    IjShapeDesc shape;           /* offset 0 */
    float       pos[3];          /* offset 24 */
    float       rot[4];          /* offset 36 (qx, qy, qz, qw) */
    float       dir[3];          /* offset 52 */
    float       max_distance;    /* offset 64 */
    uint32_t    layer_mask;      /* offset 68 */
    uint8_t     include_sensors; /* offset 72 */
    uint8_t     is_planar;       /* offset 73 */
    uint8_t     _pad[2];         /* offset 74 */
} IjShapeCastRequest;            /* size 76 */

typedef struct IjOverlapShapeRequest {
    IjShapeDesc shape;           /* offset 0 */
    float       pos[3];          /* offset 24 */
    float       rot[4];          /* offset 36 (qx, qy, qz, qw) */
    uint32_t    layer_mask;      /* offset 52 */
    uint8_t     include_sensors; /* offset 56 */
    uint8_t     is_planar;       /* offset 57 */
    uint8_t     _pad[2];         /* offset 58 */
} IjOverlapShapeRequest;         /* size 60 */

IJ_API void*    ij_alloc(uint32_t size);
IJ_API void     ij_free(void* ptr);
IJ_API uint32_t ij_version(void);

IJ_API uint32_t ij_world_create(
    uint32_t max_bodies,
    uint32_t max_body_pairs,
    uint32_t max_contact_constraints,
    int32_t  worker_threads,
    uint32_t velocity_iterations,
    uint32_t position_iterations);
IJ_API void ij_world_destroy(uint32_t world);
IJ_API void ij_world_set_gravity(uint32_t world, float gx, float gy, float gz);

/* hull_verts are the points of a convex hull or polygon. For a height field they are the heights of a square, one a meter
   and row by row along X, around the body in the middle; hull_vert_count is how many there are in all. */
IJ_API uint32_t ij_body_create(
    uint32_t          world,
    const IjBodyDesc* desc,
    const float*      hull_verts,
    uint32_t          hull_vert_count);
IJ_API void ij_body_destroy(uint32_t world, uint32_t body_handle);
IJ_API void ij_body_set_pose(
    uint32_t world, uint32_t body_handle,
    float px, float py, float pz,
    float qx, float qy, float qz, float qw,
    uint32_t activate);
IJ_API void ij_body_set_velocity(
    uint32_t world, uint32_t body_handle,
    float lx, float ly, float lz,
    float ax, float ay, float az,
    uint32_t activate);
IJ_API void ij_body_move_kinematic(
    uint32_t world, uint32_t body_handle,
    float px, float py, float pz,
    float qx, float qy, float qz, float qw,
    float dt);
IJ_API void ij_body_add_force(
    uint32_t world, uint32_t body_handle,
    float fx, float fy, float fz,
    float tx, float ty, float tz);
IJ_API void ij_body_add_impulse(
    uint32_t world, uint32_t body_handle,
    float lx, float ly, float lz,
    float ax, float ay, float az);
IJ_API void ij_body_set_dynamic_props(
    uint32_t              world,
    uint32_t              body_handle,
    const IjDynamicProps* props);
IJ_API uint32_t ij_body_get_info(
    uint32_t     world,
    uint32_t     body_handle,
    IjBodyState* out_state);

IJ_API uint32_t ij_joint_create(uint32_t world, const IjJointDesc* desc);
IJ_API uint32_t ij_joint_update_motor(
    uint32_t world,
    uint32_t joint_handle,
    float    target,
    float    max_force,
    uint32_t position_mode);
IJ_API void ij_joint_destroy(uint32_t world, uint32_t joint_handle);

IJ_API uint32_t ij_character_create(
    uint32_t               world,
    const IjCharacterDesc* desc,
    float                  px,
    float                  py,
    float                  pz);
IJ_API void ij_character_destroy(uint32_t world, uint32_t char_handle);
IJ_API void ij_character_prepare(
    uint32_t                world,
    uint32_t                char_handle,
    const IjCharacterInput* input);

IJ_API void ij_world_step(uint32_t world, float dt, int32_t collision_steps);

// An image of all that the next step goes by. The world can go back to it as often as wanted, and then goes on exactly as it
// did, with the same handles for what was made or removed since. Give an image that is no longer needed to take the new one in
// its memory, or 0. Answers the image, or 0 for a world or an image that is not there. Call these three between two steps.
IJ_API uint32_t ij_world_capture(uint32_t world, uint32_t image);
IJ_API uint32_t ij_world_go_back(uint32_t world, uint32_t image);
IJ_API void ij_world_drop_image(uint32_t world, uint32_t image);

IJ_API uint32_t ij_world_copy_active_states(
    uint32_t     world,
    IjBodyState* out_buf,
    uint32_t     capacity);
IJ_API uint32_t ij_world_copy_all_states(
    uint32_t     world,
    IjBodyState* out_buf,
    uint32_t     capacity);
IJ_API uint32_t ij_world_copy_character_results(
    uint32_t           world,
    IjCharacterResult* out_buf,
    uint32_t           capacity);

IJ_API void ij_world_get_event_counts(
    uint32_t  world,
    uint32_t* out_started,
    uint32_t* out_ended);
IJ_API void ij_world_drain_events(
    uint32_t           world,
    IjContactEvent*    out_started,
    uint32_t           cap_started,
    IjContactEndEvent* out_ended,
    uint32_t           cap_ended);
IJ_API uint32_t ij_world_get_stats(uint32_t world, IjWorldStats* out_stats);

IJ_API uint32_t ij_query_raycast(
    uint32_t          world,
    const IjRayQuery* q,
    const uint64_t*   exclude_entities,
    uint32_t          exclude_count,
    IjQueryHit*       out_hits,
    uint32_t          capacity);
IJ_API uint32_t ij_query_shape_cast(
    uint32_t                world,
    const IjShapeCastQuery* q,
    const float*            hull_verts,
    uint32_t                hull_vert_count,
    const uint64_t*         exclude_entities,
    uint32_t                exclude_count,
    IjQueryHit*             out_hit);
IJ_API uint32_t ij_query_overlap_shape(
    uint32_t                   world,
    const IjOverlapShapeQuery* q,
    const float*               hull_verts,
    uint32_t                   hull_vert_count,
    const uint64_t*            exclude_entities,
    uint32_t                   exclude_count,
    uint64_t*                  out_entities,
    uint32_t                   capacity);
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
    uint32_t        capacity);
IJ_API uint32_t ij_query_raycast_batch(
    uint32_t                world,
    const IjRaycastRequest* reqs,
    uint32_t                count,
    IjQueryHit*             out_hits,
    uint8_t*                out_hit_flags);
IJ_API uint32_t ij_query_shape_cast_batch(
    uint32_t                  world,
    const IjShapeCastRequest* reqs,
    uint32_t                  count,
    IjQueryHit*               out_hits,
    uint8_t*                  out_hit_flags);
IJ_API uint32_t ij_query_overlap_shape_batch(
    uint32_t                     world,
    const IjOverlapShapeRequest* reqs,
    uint32_t                     count,
    uint64_t*                    out_entities,
    uint32_t                     entity_cap,
    uint32_t*                    out_offsets,
    uint32_t*                    out_counts);

#ifdef __cplusplus
}
#endif

#endif /* ICICLE_JOLT_H */

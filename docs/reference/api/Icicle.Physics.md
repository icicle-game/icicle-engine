# Icicle.Physics

The types of `Icicle.Physics` that a Game uses. Written by a test from the comments in the sources, do not edit.

- [CameraOrbit](#cameraorbit): Radians, world units, and the seconds to halve the remaining distance.
- [CharacterGroundState](#charactergroundstate): Ground contact classification reported by `CharacterController` and `CharacterController2D`.
- [CharacterMove](#charactermove): What the Game wants a `CharacterController` to do in the next physics step.
- [CharacterMove2D](#charactermove2d): What the Game wants a `CharacterController2D` to do in the next physics step.
- [CharacterMoveFlags](#charactermoveflags): Bit flags stored on `icicle.CharacterMove.flags` and `icicle.CharacterMove2D.flags`.
- [CharacterState](#characterstate): What became of a `CharacterController` in the latest physics step.
- [CharacterState2D](#characterstate2d): What became of a `CharacterController2D` in the latest physics step.
- [Collider](#collider): Shape and surface of a `RigidBody`, without which it does nothing.
- [ColliderFlags](#colliderflags): Bit flags stored on `icicle.Collider.flags` and `icicle.Collider2D.flags`.
- [ColliderShapeKind](#collidershapekind): The shapes of 3D Colliders, all convex but the last.
- [CollisionStarted](#collisionstarted): Sent when two Colliders begin to touch, one of which is a sensor or has the events flag.
- [FollowCamera](#followcamera): A Camera that follows an Entity from a distance and comes closer when something is in the way; each Camera needs one of its own.
- [NavAgent](#navagent): Walks a root Entity over the baked NavMesh, through its `CharacterMove` when it has one and by writing its Transform when not.
- [NavAgentState](#navagentstate): How a `NavAgent` gets on.
- [NavAgentStatus](#navagentstatus): Steering status reported by `NavComponents.NavAgentState`.
- [NavMesh](#navmesh): Immutable baked 2.5D NavMesh supporting grid-indexed nearest-point projection and reusable-scratch pathfinding.
- [NavMeshStore](#navmeshstore): Runtime NavMesh resource holder inserted by `NavPlugin`.
- [NavNearestResult](#navnearestresult): The point of the NavMesh that is nearest to a place.
- [NavPlugin](#navplugin): Navigation Plugin (`icicle.nav`) integrating pure C# `NavMeshBaker` / `NavMesh`, `NavAgent` steering, `NavBoundsVolume` / `NavModifierVolume`, and all `nav.*` RPC methods.
- [OverlapShapeRequest](#overlapshaperequest): Single 3D shape-overlap entry passed to `PhysicsQueries.OverlapShapeBatch`.
- [PhysicsPlugin](#physicsplugin): Backend-neutral physics contract Plugin (`icicle.physics`).
- [PhysicsQueries](#physicsqueries): Asks physics what is where, with rays, shapes and points: 3D queries find only 3D Colliders, 2D queries only 2D ones, and lists of Entities always come in the same order.
- [PhysicsQueryFilter](#physicsqueryfilter): Layer mask, optional entity exclusion list, and sensor inclusion toggle for narrow-phase queries.
- [QueryHit](#queryhit): What a ray or a shape that moves through the 3D world hits.
- [QueryPose](#querypose): Where a `QueryShape` is in the world, and how it is turned.
- [QueryShape](#queryshape): A 3D shape to ask physics with: a box, ball, capsule, cylinder or convex hull.
- [Ragdoll](#ragdoll): Lets the figure below this Entity fall down limp: physics then moves every Joint that has a `RagdollPart`.
- [RagdollPart](#ragdollpart): The capsule that stands for a Joint of a limp figure, and how far it may turn.
- [RagdollPose](#ragdollpose): How a figure lies, for the Game that stands its character up there.
- [RaycastRequest](#raycastrequest): Single 3D raycast entry passed to `PhysicsQueries.RaycastBatch`.
- [RigidBody](#rigidbody): Makes an Entity with a `Collider` take part in 3D physics.
- [RigidBodyFlags](#rigidbodyflags): Bit flags stored on `icicle.RigidBody.flags` and `icicle.RigidBody2D.flags`.
- [RigidBodyKind](#rigidbodykind): Motion category of a rigid body.
- [TileColliders](#tilecolliders): Makes the solid tiles of a `TileMap` solid for 2D physics, in the part of the map where the game plays.
- [Velocity](#velocity): How fast a body moves and turns.

## CameraOrbit

`record struct CameraOrbit : IEquatable<CameraOrbit>`

Radians, world units, and the seconds to halve the remaining distance.

Used in: FeatureGallery, ThirdPerson.

- `CameraOrbit(float Distance, float Yaw = 0, float Pitch = 0, Vector3 Pivot = default(Vector3), float Radius = 0.2, float Clearance = 0.05, float HalfLife = 0.12, uint Layers = 4294967295)`: Radians, world units, and the seconds to halve the remaining distance.
- `float Distance`
- `float Yaw`
- `float Pitch`
- `Vector3 Pivot`
- `float Radius`
- `float Clearance`
- `float HalfLife`
- `uint Layers`

## CharacterGroundState

`enum CharacterGroundState`

Ground contact classification reported by `CharacterController` and `CharacterController2D`.

Used in: FirstPerson, Platformer, ThirdPerson.

- `InAir`: Touches nothing.
- `OnGround`: Stands on ground it can walk on.
- `OnSteepGround`: Touches ground that is too steep to walk on.
- `NotSupported`: Touches something that does not carry it, such as a wall, and falls.

## CharacterMove

`struct CharacterMove`

What the Game wants a `CharacterController` to do in the next physics step.

Used in: FeatureGallery, FirstPerson, ThirdPerson.

- `Vector3 Velocity`: Wanted velocity, which stays until the Game changes it. X and Z add to the velocity of the ground it stands on; Y counts only together with the jump flag.
- `CharacterMoveFlags Flags`: `CharacterMoveFlags.Jump` goes up with the Y of `CharacterMove.Velocity`, also in the air; `CharacterMoveFlags.Teleport` puts the character where its Transform is and stops its fall. The next physics step switches both off.

## CharacterMove2D

`struct CharacterMove2D`

What the Game wants a `CharacterController2D` to do in the next physics step.

Used in: Platformer.

- `Vector2 Velocity`: Wanted velocity, which stays until the Game changes it. X adds to the velocity of the ground it stands on; Y counts only together with the jump flag.
- `CharacterMoveFlags Flags`: `CharacterMoveFlags.Jump` goes up with the Y of `CharacterMove2D.Velocity`, also in the air; `CharacterMoveFlags.Teleport` puts the character where its Transform is and stops its fall. The next physics step switches both off.

## CharacterMoveFlags

`enum CharacterMoveFlags`

Bit flags stored on `icicle.CharacterMove.flags` and `icicle.CharacterMove2D.flags`.

Used in: FirstPerson, Platformer, ThirdPerson.

- `None`
- `Jump`: Takes the Y of the wanted velocity as the speed upwards, also in the air.
- `Teleport`: Puts the character where its Transform is and stops its fall.

## CharacterState

`struct CharacterState`

What became of a `CharacterController` in the latest physics step. Physics writes it, and a Game only reads it.

Used in: FeatureGallery, FirstPerson, ThirdPerson.

- `CharacterGroundState GroundState`: What it stands on after the latest physics step: nothing, walkable ground, ground steeper than MaxSlopeAngle, or something it touches that does not carry it.
- `Vector3 GroundNormal`: Direction away from the ground it touches, of length 1; zero in the air.
- `Vector3 GroundVelocity`: Velocity of the ground under it, such as that of a moving platform; zero in the air.
- `Vector3 Velocity`: Velocity that the latest physics step moved it with, including gravity, the ground and Volumes. The character may have moved less, as against a wall.

## CharacterState2D

`struct CharacterState2D`

What became of a `CharacterController2D` in the latest physics step. Physics writes it, and a Game only reads it.

Used in: Platformer.

- `CharacterGroundState GroundState`: What it stands on after the latest physics step: nothing, walkable ground, ground steeper than MaxSlopeAngle, or something it touches that does not carry it.
- `Vector2 GroundNormal`: Direction away from the ground it touches, of length 1; zero in the air.
- `Vector2 GroundVelocity`: Velocity of the ground under it, such as that of a moving platform; zero in the air.
- `Vector2 Velocity`: Velocity that the latest physics step moved it with, including gravity, the ground and Volumes. The character may have moved less, as against a wall.

## Collider

`struct Collider`

Shape and surface of a `RigidBody`, without which it does nothing. Its size follows the scale of the Transform.

Used in: Benchmark, NightWatch, PhysicsPile.

- `ColliderShapeKind Shape`: The shape around the Entity, with capsules and cylinders along Y. `ColliderShapeKind.ConvexHull` wraps the points of an `icicle.ConvexHull` Component, `ColliderShapeKind.HeightField` is the ground of a Terrain.
- `Vector3 HalfExtents`: Half the size of a box along each of its axes.
- `float Radius`: Radius of a sphere, capsule or cylinder.
- `float HalfHeight`: Half the height of a cylinder, or of the straight part of a capsule without its round ends.
- `float Friction`: Grip of the surface: 0 slides, 1 holds well. A contact takes the square root of the product of the values of both Colliders.
- `float Restitution`: Share of its speed that a hit gives back: 0 does not bounce, 1 bounces back in full. A contact takes the larger value of both Colliders.
- `float Density`: Kilograms per cubic meter, used when the `RigidBody.Mass` is 0. 0 counts as 1000, the density of water.
- `uint Layers`: Bits of the groups this Collider belongs to, which the masks of other Colliders, of queries and of a `PhysicsVolume` are compared with.
- `uint Mask`: Bits of the groups it collides with. Two Colliders meet only when the mask of each shares a bit with the `Collider.Layers` of the other.
- `ColliderFlags Flags`: `ColliderFlags.Sensor` makes it stop nothing and send `SensorEntered`; `ColliderFlags.Events` makes it send `CollisionStarted` when it touches something. Character controllers set off neither.

## ColliderFlags

`enum ColliderFlags`

Bit flags stored on `icicle.Collider.flags` and `icicle.Collider2D.flags`.

Used in: PhysicsPile.

- `None`
- `Sensor`: Stops nothing and reports what comes in and leaves.
- `Events`: Reports when it begins and stops touching another Collider.

## ColliderShapeKind

`enum ColliderShapeKind`

The shapes of 3D Colliders, all convex but the last.

Used in: Benchmark, PhysicsPile.

- `Box`
- `Sphere`
- `Capsule`: A cylinder along Y with round ends beyond its height.
- `Cylinder`: Along Y.
- `ConvexHull`: The smallest convex shape around the points of the `icicle.ConvexHull` Component, at least 4 that are not in one plane.
- `HeightField`: The ground of the `icicle.Terrain` on the same Entity, whose `RigidBody` is static. What comes from below passes through.

## CollisionStarted

`struct CollisionStarted`

Sent when two Colliders begin to touch, one of which is a sensor or has the events flag. Character controllers send none.

Used in: PhysicsPile.

- `Entity A`: The Entity with the lower id of the two.
- `Entity B`: The other Entity.
- `Vector3 Point`: Where they touch, in the world.
- `Vector3 Normal`: Direction from A to B at that point, of length 1.
- `uint Flags`: The flags of both Colliders together: 1 when one is a sensor, 2 when one reports events, 3 for both.

## FollowCamera

`class FollowCamera`

A Camera that follows an Entity from a distance and comes closer when something is in the way; each Camera needs one of its own.

Used in: FeatureGallery, ThirdPerson.

- `bool Obstructed`
- `bool HasTarget`
- `Transform Pose`
- `void Follow(Entity camera, Entity target, CameraOrbit orbit)`: Sets whom the Camera follows, and from where: call it again in every Step in which the player turns the view. Another Camera jumps to its place, the same one glides there.
- `void Teleport()`: Jumps to its place in the next Step, for a target that was put somewhere else.
- `SystemDefinition System(string id)`: The System that moves the Camera after physics has moved the target, for the game to register under `id`; it throws when the Camera has a parent.
- `Transform Update(Vector3 target, CameraOrbit orbit, double delta, PhysicsQueries? queries = null)`: Moves towards the requested pose and then constrains the full path from the actual pivot.

## NavAgent

`struct NavAgent`

Walks a root Entity over the baked NavMesh, through its `CharacterMove` when it has one and by writing its Transform when not.

Used in: NightWatch.

- `Vector3 Target`: Where to walk, in the world. For a place off the NavMesh the agent walks to the nearest point of the mesh and has arrived there.
- `float Speed`: Walking speed.
- `float StoppingDistance`: Distance to `NavAgent.Target`, without height, at which the agent has arrived and stops.
- `bool Active`: Whether the agent walks. Switched off, it stops its character once and then leaves the `CharacterMove` to the Game.

## NavAgentState

`struct NavAgentState`

How a `NavAgent` gets on. The navigation System writes it in every fixed update, and a Game only reads it.

Used in: NightWatch.

- `NavAgentStatus Status`: Whether the agent is off, on its way, there, or without a way to its target.
- `float RemainingDistance`: What is left of the path to the target, without height; 0 when idle or unreachable.
- `Vector3 NextWaypoint`: Corner of the path in the world that the agent walks to; its target once it is there, its own position when idle or unreachable.

## NavAgentStatus

`enum NavAgentStatus`

Steering status reported by `NavComponents.NavAgentState`.

Used in: NightWatch.

- `Idle`: The agent is not active.
- `Moving`: It is on its way.
- `Arrived`: It is within its stopping distance of the target, or of the nearest place on the NavMesh for a target off it.
- `Unreachable`: No NavMesh is baked, or no path leads to the target.

## NavMesh

`class NavMesh`

Immutable baked 2.5D NavMesh supporting grid-indexed nearest-point projection and reusable-scratch pathfinding.

Used in: NightWatch.

- `static NavMesh Empty`
- `IReadOnlyList<NavPoly> Polys`: Walkable axis-aligned polygon rectangles in deterministic bake order.
- `int PortalCount`: Total number of undirected portals connecting adjacent polygons.
- `NavNearestResult? NearestPoint(float x, float y, float z)`: Projects a world-space point onto the nearest walkable polygon (exact lowest-index tie-break).
- `Vector3[] FindPath(float sx, float sy, float sz, float gx, float gy, float gz, int maxPoints = 512)`: Computes a smoothed 3D path from start to goal, capped at `maxPoints`.
- `Vector3[] FindPath(float sx, float sy, float sz, float gx, float gy, float gz, int maxPoints, NavQueryScratch? scratch)`: Computes a smoothed 3D path reusing caller-provided `scratch` buffers.

## NavMeshStore

`class NavMeshStore : IResource<NavMeshStore>, IGoesBack`

Runtime NavMesh resource holder inserted by `NavPlugin`.

Used in: NightWatch.

- `NavMesh? Mesh`: Where agents can walk; null, and no agent finds a way, until the game bakes or sets it.

## NavNearestResult

`record struct NavNearestResult : IEquatable<NavNearestResult>`

The point of the NavMesh that is nearest to a place.

Used in: NightWatch.

- `NavNearestResult(float X, float Y, float Z, int PolyIndex)`: The point of the NavMesh that is nearest to a place.
- `float X`: Its place in the world on X.
- `float Y`: Its height in the world.
- `float Z`: Its place in the world on Z.
- `int PolyIndex`: The number of the polygon of the NavMesh that it lies on.

## NavPlugin

`static class NavPlugin`

Navigation Plugin (`icicle.nav`) integrating pure C# `NavMeshBaker` / `NavMesh`, `NavAgent` steering, `NavBoundsVolume` / `NavModifierVolume`, and all `nav.*` RPC methods. Works both standalone and alongside `PhysicsPlugin`.

Used in: NightWatch.

- `string Name = "icicle.nav"`
- `string StepSystemId = "icicle.nav.step"`
- `string BackendName = "managed-csharp"`
- `NavMesh BakeFromWorld(World world, NavBakeParams? parameters = null)`: Works out where agents can walk from the static Colliders that are there now, and lets every `NavAgent` use it: call it again when the level has changed. It throws when there are more than 2048 cells to a side, which is 512 m of the default ones: take larger cells, or lay a `NavBoundsVolume` around the part that agents walk in.
- `SystemDefinition StepSystem`
- `InspectionMethodDefinition BakeMethod`
- `InspectionMethodDefinition FindPathMethod`
- `InspectionMethodDefinition NearestPointMethod`
- `InspectionMethodDefinition StatsMethod`
- `InspectionMethodDefinition PolygonsMethod`
- `InspectionMethodDefinition ClearMethod`
- `PluginDefinition Instance`: Moves every `NavAgent` to its target once the game has baked a NavMesh; a Project turns it on with `[plugins."icicle.nav"]` in `project.icicle`.

## OverlapShapeRequest

`record struct OverlapShapeRequest : IEquatable<OverlapShapeRequest>`

Single 3D shape-overlap entry passed to `PhysicsQueries.OverlapShapeBatch`.

Used in: Benchmark.

- `OverlapShapeRequest(QueryShape Shape, QueryPose Pose, uint LayerMask = 4294967295, bool IncludeSensors = true)`: Single 3D shape-overlap entry passed to `PhysicsQueries.OverlapShapeBatch`.
- `QueryShape Shape`
- `QueryPose Pose`
- `uint LayerMask`
- `bool IncludeSensors`

## PhysicsPlugin

`static class PhysicsPlugin`

Backend-neutral physics contract Plugin (`icicle.physics`). Requires a Plugin providing `PhysicsContracts.BackendContractId`.

Used in: Benchmark, FeatureGallery, FirstPerson, Platformer, ThirdPerson.

- `string Name = "icicle.physics"`
- `string PhysicsSetId = "icicle.physics"`: The Systems of `CoreSchedules.FixedUpdate` that move bodies and characters: a System that writes a `CharacterMove` or a force runs before it, one that reads what came of it after it.
- `string PhysicsVolumeSetId = "icicle.physics.volume"`
- `SystemSetDefinition PhysicsSet`
- `SystemSetDefinition PhysicsVolumeSet`
- `PluginDefinition Instance`: Physics without the engine that computes it; `JoltPhysicsPlugin.Instance` brings both, and a Project turns that one on with `[plugins."icicle.physics.jolt"]` in `project.icicle`.

## PhysicsQueries

`abstract class PhysicsQueries : IResource<PhysicsQueries>`

Asks physics what is where, with rays, shapes and points: 3D queries find only 3D Colliders, 2D queries only 2D ones, and lists of Entities always come in the same order.

Used in: Benchmark, FeatureGallery, NightWatch.

- `QueryHit? Raycast(Vector3 origin, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null)`: The nearest 3D Collider along `direction` within `maxDistance` meters, or null; sensors count unless the filter leaves them out.
- `QueryHit[] RaycastAll(Vector3 origin, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null)`
- `QueryHit? ShapeCast(in QueryShape shape, in QueryPose pose, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null)`
- `Entity[] OverlapShape(in QueryShape shape, in QueryPose pose, PhysicsQueryFilter? filter = null)`
- `int OverlapShape(in QueryShape shape, in QueryPose pose, List<Entity> destination, PhysicsQueryFilter? filter = null)`: Clears `destination`, writes overlapping entities in ascending `Entity.Raw` order, and returns the hit count.
- `Entity[] OverlapPoint(Vector3 point, PhysicsQueryFilter? filter = null)`
- `int RaycastBatch(ReadOnlySpan<RaycastRequest> requests, Span<QueryHit?> results)`: Evaluates a batch of 3D nearest-hit raycasts, writing each hit or `null` to `results` and returning total hits.
- `int ShapeCastBatch(ReadOnlySpan<ShapeCastRequest> requests, Span<QueryHit?> results)`: Evaluates a batch of 3D nearest-hit shape casts, writing each hit or `null` to `results` and returning total hits.
- `int OverlapShapeBatch(ReadOnlySpan<OverlapShapeRequest> requests, Span<Entity> entities, Span<int> offsets = default(Span<int>), Span<int> counts = default(Span<int>))`: Evaluates a batch of 3D shape overlaps into a flat CSR entity buffer (pass empty `entities` for a count-only pass) and returns total overlapping entities across all requests.
- `QueryHit2D? Raycast2D(Vector2 origin, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null)`
- `QueryHit2D[] RaycastAll2D(Vector2 origin, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null)`
- `QueryHit2D? ShapeCast2D(in QueryShape2D shape, in QueryPose2D pose, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null)`
- `Entity[] OverlapShape2D(in QueryShape2D shape, in QueryPose2D pose, PhysicsQueryFilter? filter = null)`
- `Entity[] OverlapPoint2D(Vector2 point, PhysicsQueryFilter? filter = null)`
- `PhysicsBodyInfo? GetBody(Entity entity)`
- `PhysicsBodyInfo[] GetBodies()`
- `PhysicsStats GetStats()`

## PhysicsQueryFilter

`record struct PhysicsQueryFilter : IEquatable<PhysicsQueryFilter>`

Layer mask, optional entity exclusion list, and sensor inclusion toggle for narrow-phase queries.

Used in: FeatureGallery.

- `PhysicsQueryFilter(uint Mask = 4294967295, IReadOnlyList<Entity>? Exclude = null, bool IncludeSensors = true)`: Layer mask, optional entity exclusion list, and sensor inclusion toggle for narrow-phase queries.
- `uint Mask`
- `IReadOnlyList<Entity>? Exclude`
- `bool IncludeSensors`
- `static PhysicsQueryFilter All`
- `bool IsExcluded(Entity entity)`

## QueryHit

`record struct QueryHit : IEquatable<QueryHit>`

What a ray or a shape that moves through the 3D world hits.

Used in: Benchmark, FeatureGallery.

- `QueryHit(Entity Entity, float Distance, Vector3 Point, Vector3 Normal)`: What a ray or a shape that moves through the 3D world hits.
- `Entity Entity`: The Entity with the Collider.
- `float Distance`: How far it went before it hit.
- `Vector3 Point`: Where it touches the Collider, in the world.
- `Vector3 Normal`: The direction straight out of the surface there.

## QueryPose

`record struct QueryPose : IEquatable<QueryPose>`

Where a `QueryShape` is in the world, and how it is turned.

Used in: Benchmark.

- `QueryPose(Vector3 Translation, Quaternion Rotation)`: Where a `QueryShape` is in the world, and how it is turned.
- `Vector3 Translation`
- `Quaternion Rotation`
- `static QueryPose Identity`
- `static QueryPose At(Vector3 translation)`: At this place in the world, not turned.

## QueryShape

`record struct QueryShape : IEquatable<QueryShape>`

A 3D shape to ask physics with: a box, ball, capsule, cylinder or convex hull.

Used in: Benchmark.

- `QueryShape(ColliderShapeKind Kind, Vector3 HalfExtents = default(Vector3), float Radius = 0.5, float HalfHeight = 0.5, Vector3[]? Vertices = null)`: A 3D shape to ask physics with: a box, ball, capsule, cylinder or convex hull.
- `ColliderShapeKind Kind`
- `Vector3 HalfExtents`
- `float Radius`
- `float HalfHeight`
- `Vector3[]? Vertices`
- `static QueryShape Box(Vector3 halfExtents)` and 1 more: A box, given by half its width, height and depth in meters.
- `static QueryShape Sphere(float radius)`: A ball of this radius in meters.
- `static QueryShape Capsule(float radius, float halfHeight)`
- `static QueryShape Cylinder(float radius, float halfHeight)`
- `static QueryShape ConvexHull(Vector3[] vertices)`
- `static bool SpansVolume(ReadOnlySpan<Vector3> points)`: True when `points` do not all lie in one plane.

## Ragdoll

`struct Ragdoll`

Lets the figure below this Entity fall down limp: physics then moves every Joint that has a `RagdollPart`. It belongs on the Animation Player.

Used in: FeatureGallery.

- `bool Limp`: On, the figure falls and lies the way physics moves it, and a `CharacterController` above it takes no part in physics. Off, the figure goes back to its animation.
- `Vector3 Velocity`: The speed along the axes of the world that every part gets once, on top of its own: how the figure moved before it fell, and the blow that felled it. It goes back to 0 once a limp figure has it.
- `float Friction`: Newton meters with which every joint resists turning. A little lets the figure come to rest, a lot makes it stiff.
- `float BlendOut`: How long the figure takes to go from the way it lay to its animation once `Ragdoll.Limp` is off.
- `uint Layers`: Bits of the groups the parts belong to, which the masks of Colliders and queries are compared with.
- `uint Mask`: Bits of the groups the parts collide with.

## RagdollPart

`record struct RagdollPart : IEquatable<RagdollPart>`

The capsule that stands for a Joint of a limp figure, and how far it may turn. A part hangs on the nearest Joint above it that is a part too; one part has none, and the whole figure hangs on it.

Used in: FeatureGallery.

- `Vector3 From`: Where the middle line of the capsule starts, in the space of the Joint.
- `Vector3 To`: Where the middle line of the capsule ends, in the space of the Joint. The Joint turns around the direction from `RagdollPart.From` to here when it twists.
- `float Radius`: Radius of the capsule.
- `float Mass`: Kilograms. Parts that hang on each other hold best when one is not more than a few times as heavy as the other.
- `Vector3 Axis`: The axis around which the Joint bends, in its own space: for a knee, from one side of the leg to the other.
- `float BendMin`: How far it bends one way from `RagdollPart.Rest`: the least angle around `RagdollPart.Axis`.
- `float BendMax`: How far it bends the other way from `RagdollPart.Rest`: the largest angle around `RagdollPart.Axis`.
- `float Side`: How far it swings to either side, square to the bend. 0 makes it a hinge, like a knee.
- `float Twist`: How far it turns around its own length either way.
- `Quaternion Rest`: The rotation from which all angles count, relative to the part it hangs on. For the part that hangs on none, the one it has below the Ragdoll when the figure stands upright and looks along -Z.

## RagdollPose

`record struct RagdollPose : IEquatable<RagdollPose>`

How a figure lies, for the Game that stands its character up there.

Used in: FeatureGallery.

- `RagdollPose(Vector3 Position, float Yaw, bool FaceUp)`: How a figure lies, for the Game that stands its character up there.
- `Vector3 Position`: The ground under the hips of a figure that lies: the lowest point of the `RagdollPart` that all others hang on.
- `float Yaw`: Radians around Y that a figure which looks along -Z has to be turned to stand up the shortest way: on its back it then looks to where its feet are, on its belly to where its head is.
- `bool FaceUp`: Whether it lies on its back.
- `static RagdollPose Root(World world, Entity ragdoll)`: How the figure below `ragdoll` is shown now, limp or not.

## RaycastRequest

`record struct RaycastRequest : IEquatable<RaycastRequest>`

Single 3D raycast entry passed to `PhysicsQueries.RaycastBatch`.

Used in: Benchmark.

- `RaycastRequest(Vector3 Origin, Vector3 Direction, float MaxDistance, uint LayerMask = 4294967295, bool IncludeSensors = true)`: Single 3D raycast entry passed to `PhysicsQueries.RaycastBatch`.
- `Vector3 Origin`
- `Vector3 Direction`
- `float MaxDistance`
- `uint LayerMask`
- `bool IncludeSensors`

## RigidBody

`struct RigidBody`

Makes an Entity with a `Collider` take part in 3D physics. Only a root Entity gets a body: a child is left out with a warning.

Used in: Benchmark, PhysicsPile.

- `RigidBodyKind Kind`: What moves the body: `RigidBodyKind.Static` nothing, `RigidBodyKind.Dynamic` physics, `RigidBodyKind.Kinematic` the Game by writing its Transform, which pushes dynamic bodies aside.
- `float Mass`: Kilograms of a dynamic body. 0 takes them from the size and the `Collider.Density` of its Collider.
- `float LinearDamping`: How quickly a dynamic body slows down by itself, per second: 0 not at all, 1 to about a third of its speed in a second.
- `float AngularDamping`: How quickly a dynamic body stops turning by itself, per second: 0 not at all, 1 to about a third of its spin in a second.
- `float GravityScale`: How strongly `Gravity` pulls a dynamic body: 0 lets it float, a negative value makes it rise.
- `RigidBodyFlags Flags`: `RigidBodyFlags.CanSleep` lets the body sleep once it rests, which saves time; `RigidBodyFlags.Ccd` sweeps a fast dynamic body along its way so that it does not pass through thin Colliders.

## RigidBodyFlags

`enum RigidBodyFlags`

Bit flags stored on `icicle.RigidBody.flags` and `icicle.RigidBody2D.flags`.

Used in: Benchmark.

- `None`
- `CanSleep`: Lets the body sleep once it rests, which costs no time until something moves it.
- `Ccd`: Sweeps a fast dynamic body along its way, so that it does not pass through thin Colliders.

## RigidBodyKind

`enum RigidBodyKind`

Motion category of a rigid body.

Used in: Benchmark, PhysicsPile.

- `Static`: Never moved by physics; writing the Transform puts it elsewhere at once.
- `Dynamic`: Moved by gravity, forces and collisions; writing the Transform puts it elsewhere at once.
- `Kinematic`: Moves to where the Game writes the Transform and pushes dynamic bodies on the way, but nothing pushes it.

## TileColliders

`class TileColliders : TileEntities`

Makes the solid tiles of a `TileMap` solid for 2D physics, in the part of the map where the game plays.

Used in: Platformer.

- `TileColliders(World world, float cellSize = 1, Vector2 origin = default(Vector2))`: Makes the solid tiles of a `TileMap` solid for 2D physics, in the part of the map where the game plays.
- `int Sync(TileMap map, TileSet tiles, TileArea simulationArea)`: Puts Colliders under the solid tiles in `simulationArea` and removes those outside it, and returns how many blocks of 16 by 16 cells it built: 0 when nothing had to change.

## Velocity

`struct Velocity`

How fast a body moves and turns. Physics writes it after every physics step; what a Game writes changes the speed of a dynamic body, but not of a static or kinematic one.

Used in: Benchmark, FeatureGallery, PhysicsPile.

- `Vector3 Linear`: Speed along the axes of the world.
- `Vector3 Angular`: How fast it turns around the axes of the world.

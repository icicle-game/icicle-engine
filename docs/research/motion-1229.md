# Root motion and ragdolls: what engines do, what Jolt has, what fits us

Date 2026-12-29. Jolt read: v5.7.0, commit `cf16769`.

Line numbers refer to engine commit `c431b063`. While I was reading, the worktree also held uncommitted typed-component changes by someone else, in Icicle.Animation and `PhysicsComponents.cs` among others. Expect those lines to move.

How claims are marked:

- **[read]** I read it in source code or in our repository.
- **[page]** I fetched the vendor's page. The fetch tool returns a digest, so wording can differ from the page.
- **[search]** Seen only in a search result.
- **[ran]** I ran an experiment and this is its output.
- **[proposal]** Does not exist yet; my design.
- **[unverified]** From general knowledge or inference; check before relying on it.

---

## 1. Decision

**Root motion.** The importer takes the travel out of a clip once and stores it as a small root track in the clip. The pose that remains walks on the spot. At run time a component on the Animation Player says who receives the travel: the Player's own Transform, or the CharacterController above it. For a character, the Animation Player advances in FixedUpdate, on the same clock as the physics.

**Ragdoll.** Each simulated Joint entity gets a `RagdollPart` (a capsule and limits), and the Animation Player gets a `Ragdoll` with a `limp` switch. A ragdoll system owns the bodies. It writes the joints as the last Pose Modifier: rotations only, plus the position of the root part. The native library gains one joint kind (swing-twist) and one rule (joined bodies do not collide).

Both were tested before being recommended:

- Sharing the clock keeps the shown foot slide at or below 1.3 mm. Every way of handing travel over from the display clock gave 48 to 150 mm.
- The swing-twist prototype gives the same state hash in native and WASM builds, over 24 runs of 600 steps.

---

## 2. Part A: root motion in other engines

### 2.1 Comparison

| | Unreal | Unity | Godot 4.8 |
|---|---|---|---|
| Root | Root bone of the skeleton, enabled per clip | Humanoid: projection of the body's mass centre. Generic: the chosen Root Node | One `root_motion_track` per mixer; must name a bone |
| Extracted | Full transform; the mover then drops parts | Yaw, Y and XZ, each can be "baked into pose" instead | Full position, rotation and scale |
| Removed from pose | Root is locked to: reference pose, first frame, or zero | Pose is made relative to the Root Transform | The root bone's pose is not written at all |
| Blend | By weight of the source clips, or montages only | By weight, with `gravityWeight` blended too | Sum of `delta × weight`, divided by total weight unless `deterministic` |
| Who moves | CharacterMovement, automatically | Animator, or your `OnAnimatorMove` | Your script only |
| Clock | Mover's tick | Normal, or Animate Physics | Idle, physics or manual |

### 2.2 Unreal

- Root motion is switched on per animation asset. Root Lock is Ref Pose, Anim First Frame or Zero. "Use Normalized Root Motion Scale" exists. **[page]** (dev.epicgames.com, "Root Motion in Unreal Engine")
- AnimInstance modes: No Extraction, Ignore, From Everything, From Montages Only. "From Everything" blends by the weight of the source assets and is described as unsuitable for network play; "Montages Only" is the network-safe one. **[page]**
- Walking or falling: the Z of root motion is ignored and gravity applies. Flying: all of it is used and gravity is ignored. **[page]**
- Networking: saved moves carry the montage, its track position and movement parameters. Simulated proxies use `RepRootMotion` instead of normal movement replication. The server ticks the pose with the move's delta time. **[page]** ("Understanding Networked Movement in the Character Movement Component")
- That last point is the useful one for us: **the pose is advanced inside the movement tick, not beside it.**
- User reports: "Everything" mode disturbs falling and client velocity. **[search]**
- The engine source needs a login, so I did not check the internals. **[unverified]**
- Distance matching and motion matching choose *which time of a clip* to play. They do not change how travel is extracted or handed over, so they do not affect this design. **[unverified]**

### 2.3 Unity

Pages: docs.unity.com, 6000.0, "Root Motion – how it works", `Animator.applyRootMotion`, `OnAnimatorMove`.

- Body Transform is the humanoid mass centre; Root Transform is its projection on the Y plane, computed at run time. **[page]**
- Generic rigs use the transform set in Root Node, and the pose is made relative to it. **[page]**
- Bake Into Pose exists separately for rotation, Y and XZ. Most clips should bake Y. Baking XZ on idles stops slow drift. **[page]**
- `gravityWeight` is 1 when Y is baked, 0 otherwise, and is blended during transitions. **[page]**
- `applyRootMotion` has no effect once the script implements `OnAnimatorMove`. The documented hand-over divides `deltaPosition` by delta time, keeps the Rigidbody's own Y velocity, and rotates the body by `deltaRotation`. **[page]**
- Known trouble:
  - A Rigidbody with root motion needs the Animate Physics mode, else motion turns erratic because the two rates differ (issue 986350, "By Design"). **[search]**
  - Jitter reported even with that mode ([forum thread](https://discussions.unity.com/t/root-motion-animation-with-rigidbody-jitter/651989)). **[page]**
  - Gravity stops with two or more layers and root motion on (UUM-54179, "Won't Fix"). **[search]**
  - Root motion on additive layers is ignored on purpose (issue 1038127). **[search]**

### 2.4 Godot 4.8

Source: `scene/animation/animation_mixer.cpp`, `doc/classes/AnimationMixer.xml`, tag `4.8-stable`.

- `root_motion_track` names one bone. The mixer cancels it visually and applies nothing itself. **[read]**
- Per frame, each track adds `(value(t1) − value(t0)) × blend` to a cache (lines 1353–1420). A wrapped loop is split into `t0 → end` and `start → t1`. Only one wrap is handled. **[read]**
- Position, rotation and scale are all taken, Y included. **[read]**
- The `*_accumulator` getters return blended absolute values and jump at the loop point. **[read]**
- The documented use is `velocity = get_quaternion() * get_root_motion_position() / delta`, then `move_and_slide()`. That is only right if the mixer runs in the physics callback. **[read]** for the code, **[unverified]** for the conclusion.

### 2.5 What to take from this

1. Yaw and XZ go to the mover; Y stays in the pose unless the clip asks for it. Unreal and Unity agree.
2. Blend the *deltas* by weight. Never blend absolute root positions.
3. Split a loop at the wrap, and allow more than one wrap in a step.
4. Leave additive layers out.
5. Advance the pose on the mover's clock.
6. Godot's "one track for the whole mixer" has a hole: an in-place clip contributes zero and brakes the character in a blend. The clip itself must say whether it carries travel.

---

## 3. Experiment 1: how travel reaches a fixed-step mover

Our schedule runs FixedUpdate (0 to N steps) and then PostUpdate, where animation advances. I simulated five hand-over rules against clips averaging 1.5 m/s. Frame patterns: 60, 144 and 30 fps, random 10–24 ms, and one 100 ms hitch. "Slide" is how far the shown body and the shown pose drift apart, which is what a viewer sees as sliding feet.

| Rule | Slide | Other result **[ran]** |
|---|---|---|
| **Same clock** (Player advances in FixedUpdate) | **≤ 1.3 mm** | Distance exact; velocity equals the clip's |
| Latest frame's rate | 48–150 mm | Loses up to 3 cm of distance |
| Pending travel spent in the first step | 69–145 mm | ±25 % velocity at 144 fps; up to 9 m/s after the hitch |
| Pending travel split over the steps | 69–145 mm | Same class of error |
| Owed travel plus extrapolation | 50–60 mm on uneven clips | Velocity goes negative, to −0.6 m/s |

"Same clock" shows the pose one fixed step late, exactly as physics interpolation already shows the body. ADR 0028 foresaw this: it says animation sampling can be moved into `fixedUpdate` as a setting when synchronisation is needed. **[read]**

---

## 4. Part B: ragdolls in other engines

### 4.1 Unreal

- A Physics Asset holds one body per bone and constraints with Swing 1, Swing 2 and Twist, each Free, Limited or Locked. **[page]**
- Projection "only works well if the chain is not interacting with other objects". **[page]**
- Partial ragdoll: `Set All Bodies Below Simulate Physics` plus a physics blend weight per body (1 = physics, 0 = animation). Physical Animation adds motor strength per profile. **[page]**
- Getting up: a Pose Snapshot stores the ragdoll's final pose, and the graph blends from it into the get-up montage. **[page]**

### 4.2 Unity

- Ragdoll Wizard numbers, from Unity's public C# source, `RagdollBuilder.cs`. Total mass 20. **[read]**

| Part | Relative density | Twist min / max, swing (deg) | Capsule radius ÷ bone length |
|---|---|---|---|
| Pelvis | 2.5 | – | box |
| Thigh | 1.5 | −20 / 70, 30 | 0.30 |
| Shin | 1.5 | −80 / 0, 0 | 0.25 |
| Spine | 2.5 | −20 / 20, 10 | box |
| Upper arm | 1.0 | −70 / 10, 50 | 0.25 |
| Forearm | 1.0 | −90 / 0, 0 | 0.20 |
| Head | 1.0 | −40 / 25, 25 | sphere |

- The Wizard puts the *twist* axis on the limb's bend axis, because only twist has separate minimum and maximum. **[read]**
- Stability page: **[page]**
  - Use limits of 0 (locked) or at least 5–15°.
  - A mass ratio of 2 is fine, 10 jitters.
  - Raise solver iterations to 10–20 against jitter.
  - Avoid scale other than 1.
  - Lower the maximum depenetration velocity when parts start inside something.

### 4.3 Godot

- `PhysicalBoneSimulator3D` is a skeleton modifier. While simulating it writes the bone's global pose; `influence` blends 0 to 1; simulation can start for a list of bones only. **[read]**
- "Create Physical Skeleton" makes capsules with radius 0.1 × length, and pin joints. **[read]**
- The tutorial says pins crumple. Use hinges at elbows and knees, cones at shoulders, hips and neck: swing 20–90°, twist 20–45°. Drop small bones. Keep the character's own capsule out of the mask or it will "wildly bounce around". **[read]** (`tutorials/physics/ragdoll_system.rst`)
- `Joint3D.exclude_nodes_from_collision` defaults to true. **[read]**

### 4.4 What Jolt v5.7.0 already has

All **[read]**. Paths are under `Jolt/`.

| Piece | What it does | Use it? |
|---|---|---|
| `SwingTwistConstraint` | Two swing half-angles (cone or pyramid), twist min and max, friction torque in N m, motors. Swing is symmetric only | **Yes** |
| `Ragdoll`, `RagdollSettings` | A container; it uses only public body and constraint calls | No |
| `Stabilize()` (`Ragdoll.cpp:51`) | Clamps child/parent mass ratio to 0.8–1.2 keeping the total; raises parent inertia, at most ×2 | No; see 5.3 |
| `CalculateConstraintPriorities` | Solves joints nearer the root at higher priority | No |
| `DisableParentChildCollisions` | Fills a `GroupFilterTable`, optionally also for pairs that overlap in a given pose | The rule yes, the class no |
| `CalculateBodyIndexToConstraintIndex` | A lookup needed only for motor driving | No |
| `DriveToPoseUsingKinematics` | `MoveKinematic` per body | Not now |
| `DriveToPoseUsingMotors` | Position motors toward a pose; asserts on joint types it does not know | Not now |
| `SkeletonMapper` | Maps a coarse ragdoll skeleton to a fine one | No: our joints are entities |

Two details that shape the design:

- `SkeletonMapper::LockTranslations` exists because constraints always stretch a little under load; keeping bone lengths hides it (`SkeletonMapper.h:84`). So **write rotations, not positions**.
- An asymmetric joint such as a knee needs its parent twist axis turned to the middle of the range. Jolt's own sample admits it skips this (`Samples/Utils/RagdollLoader.cpp:266`).

Sample numbers (`RagdollLoader.cpp`), limits as twist/normal/plane in degrees: body 5/10/10, head 90/45/45, upper arm 45/90/45, forearm 45/0/90, thigh 45/45/45, shin 45/0/60. `Human.tof` uses damping 0.05 and friction 0.15. **[read]**

---

## 5. Experiment 2: a ragdoll of our own figure in Jolt

### 5.1 Setup

I patched a scratch copy of `IcicleJolt.cpp` and drove it through the C ABI only.

- Figure: the 11 joints of Templates/ThirdPerson, 70 kg in total.
- Masses (kg): pelvis 10, torso 25, head 5.6, upper arm 2, forearm 1.6, thigh 8, shin 4.3.
- Scenes: **fall** (from standing, pushed at 2 m/s), **trip** (over a 0.5 m block), **drop** (from 2.5 m, random pose and spin). 24 seeds each, 600 steps at 60 Hz.
- Solver: 8 velocity and 2 position iterations, as today. Ground friction 0.6.

### 5.2 Results **[ran]**

"Stretch" is the largest gap at any joint at any time. "Rest" is the largest gap at the last step. "Sleep" is the slowest seed.

| Setup | Scene | Stretch median / max (mm) | Rest (mm) | Sleep (s) | Still moving at 10 s |
|---|---|---|---|---|---|
| Joined bodies collide (today) | fall | 72.7 / 77.5 | 77.2 | – | 1 of 24 |
| | drop | 77.0 / 85.0 | 74.7 | – | 3 of 24 |
| Joined bodies do not collide | fall | 21.5 / 59.1 | 10.2 | – | 2 of 24 |
| + joint friction 3 N m | fall | 22.1 / 35.2 | 21.0 | 2.63 | 0 |
| | trip | 20.6 / 36.3 | 10.8 | 3.10 | 0 |
| | drop | 33.1 / 75.7 | 26.3 | 3.00 | 0 |
| + mass clamp and inertia | fall | 15.4 / 24.1 | 1.3 | 2.40 | 0 |
| | drop | 36.2 / 71.7 | 9.9 | 2.50 | 0 |
| + clamp, inertia, `substeps = 2` | fall | 5.4 / 7.9 | 0.0 | 2.90 | 0 |
| | drop | 15.0 / 21.7 | 0.1 | 3.45 | 0 |

- Limits are passed briefly on impact, then recover. Friction 3 N m: up to 12.7° bend and 7.8° twist in the fall, 19.7° and 27.0° in the drop. At rest: at most 1.1° and 1.8°.
- Excluding *every* pair that overlaps in the rest pose gave the same numbers as excluding joined pairs only. This figure needs no more.
- Piles of 10 and 20 figures, dropped from up to 20 m: stretch 84 and 133 mm at 16–21 m/s, asleep after 3.2 and 4.3 s. The slowest single step was 0.25–2.7 ms across runs; that timing is rough.
- **Native and WASM state hashes are equal** for all three scenes: 24 runs × 600 steps, half of them with pose motors on.
  - My first comparison differed. The cause was my test driver, which drew random numbers inside function arguments; GCC and Clang evaluate those in different orders. Test code for this feature must avoid that.
- WASM size: 555,855 → 578,543 bytes; Brotli 138,530 → 142,871 (+4.3 kB, 3.1 %). That includes a motor function I do not recommend adding now. My unmodified build has the same byte count as the shipped module.

### 5.3 What the numbers decide

1. Not colliding with the joined body is **required**, not a nicety.
2. Joint friction of about 3 N m is what lets a body come to rest. Without it some seeds never do.
3. Mass clamping improves stretch, but writing rotations only already hides stretch, and authored masses never jittered. Leave `Stabilize` out. `substeps` already exists as a Jolt plugin setting and helps more.

---

## 6. Part C: our code

Paths are under `IcicleEngine/Src`. All **[read]**.

### 6.1 Order today

```
FixedUpdate × N   Game (before PhysicsSet) → prepare → step → writeback → record
Update            Game
PostUpdate        icicle.animation:  bind → controller → advance → apply
                  icicle.transform:  propagate
                  icicle.pose:       FootIk → TwoBoneIk → Fabrik → VRM look-at → spring bones
                  physics.interpolate (after propagate and icicle.pose)
```

### 6.2 Root motion

- Clip data is `AnimationClipData` (`Icicle.Animation/Animation.cs:137`): channels, duration, target paths, events. Nothing about a root.
- `GltfImporter.BakeClip` (`:755`) keeps every channel as it is, the hip travel included. The settings schema (`:60–78`) refuses unknown keys, so a new table must be added there.
- Slot time moves in `AdvanceClipSlot` (`:1802`), which already knows about wraps and `once`. Weights are normalised in `AccumulateSlotsIntoScratch` (`:2025`).
- The controller and advance systems use only `Time.Dt` and Player rows. Inside FixedUpdate `Time.Dt` is the fixed step, so the same bodies can run there.
- `PrepareCharacters` (`Icicle.Physics/PhysicsSync.cs`) reads `CharacterMove.velocity`. The character's rotation is never written by physics, and `StepPoses` already interpolates it, so it is free to carry yaw.
- On the ground the native character ignores desired Y. With the jump flag set, Y is taken as given and gravity is off for that step (`IcicleJolt.cpp:2458`). Clips with height need no native change.

### 6.3 Ragdoll

- `PhysicsSync.cs:515–517` refuses a RigidBody that has a parent. A teleport is any Transform that differs bit for bit from the last written pose, and animation rewrites joints every frame. Lifting the rule would teleport every body every frame.
- `IPhysicsWorld.CreateBody` takes any Entity. Writeback skips entities missing from `s.Bodies`, but their states are in `s.ActiveSnapshots`. A separate system can therefore own bodies keyed by Joint entities. Hits, queries and `AddImpulse` then name the Joint.
- `PrepareCharacters` already removes a character it refuses (`RemoveCharacter`, then `continue`). The same path takes a limp character's capsule out of the world.
- `JointPose` sets local rotations and re-places a subtree. It does not write translations; the root part needs that added.
- `StepPoses` on a child is ignored by `InterpolateSystem` (filter `Without ChildOf`), so parts can reuse the component.
- A Collider has no offset. A body centred on the capsule, rotated so +Y runs along the bone, avoids needing one.

### 6.4 What the C ABI lacks

| Gap | Today |
|---|---|
| Swing-twist joint | Kinds 0–4 only: Fixed, Point, Distance, Hinge, Slider |
| Second axis per body | `IjJointDesc` (88 bytes) has one axis per body |
| Joint friction | None |
| Joined bodies not colliding | They collide, for **every** PhysicsJoint kind |

`GroupFilterTable` cannot be used: our `BitmaskGroupFilter` (`IcicleJolt.cpp:306`) already occupies both collision group ids with layers and masks.

### 6.5 The rigs we ship

- **Templates/ThirdPerson**: `player` (CharacterController) → `figure` (Animation Player and Controller) → 11 joints. Rigid meshes, no skin; all rest rotations are identity. Clips walk on the spot: Hips moves only in Y, 0.824–0.852 m. The game turns `figure`, not `player`.
- **Examples/NightWatch**: the same 11 joints plus clothing and a lantern. The Animation Controller sits on the moving entity, scale 1.2, moved by plain Transforms in Update and clamped to the NavMesh. No CharacterController.

Consequences: neither rig has any travel to extract, so tests need a new clip. A ragdoll must accept uniform scale, and Animation Targets that are not `icicle.Joint`.

---

## 7. Recommended design: root motion **[proposal]**

### 7.1 Author's view

Import settings, in `<file>.glb.import`:

```toml
[rootMotion]
node = "Armature/Hips"
clips = ["Walk", "Lunge", "TurnLeft"]   # left out = every clip
turn = true                             # default
height = false                          # default
```

Scene:

```toml
[entities.components."icicle.RootMotion"]
drive = "character"      # or "transform"
```

A hand-written `.anim` can hold the track directly:

```toml
[root]
target = 3537553655
height = false
times = [0.0, 0.475, 0.95]
move = [0.0, 0.0, 0.0, 0.0, 0.0, -0.71, 0.0, 0.0, -1.42]   # metres, Player space, from the first frame
turn = [0.0, 0.0, 0.0]                                     # radians about +Y, not wrapped
```

Game code does not change. `CharacterMove.velocity` still means what the player asks for.

### 7.2 Import

1. Compute the root node's pose in Player space, through its static ancestors (−90° X rotations and 0.01 scales are common).
2. Take XZ and yaw relative to the first frame; take Y only when `height` is set.
3. Divide that out of the node's own channels, at the union of their key times. Bob, pitch, roll and the first-frame offset stay in the pose.
4. Store the root track.

Errors, not guesses: unknown node, unknown clip name, a node with an animated ancestor.

### 7.3 Components

| Component | On | Fields |
|---|---|---|
| `icicle.RootMotion` | Animation Player | `drive`: `transform` or `character` |
| `icicle.RootMotionStep` (derived) | Animation Player | `move` vec3, `turn` f32, `share` f32, `height` bool |

`share` is the part of the total weight that comes from clips with a root track.

### 7.4 Blending

- One slot over `t0 → t1`: `move = R(−turn(t0)) · (m(t1) − m(t0))`, `turn = turn(t1) − turn(t0)`. At a wrap, compose `t0 → end`, whole cycles, `start → t1`.
- Slots and crossfades: weighted sum of move and turn, divided by the total weight.
- Override layers: mixed in by layer weight, only if the mask includes the root node. Additive layers: ignored.
- Clip `speed` is included because time already is. Scale is the Player's world scale.
- Final velocity is `game × (1 − share) + rootMotion`. In-place clips leave the player's own velocity alone, and a crossfade moves smoothly from one to the other.

### 7.5 Order

```
FixedUpdate   Game → [controller → advance → root motion step] → prepare → step → writeback → record
                     only Players with drive = character
PostUpdate    bind → controller → advance (all other Players) → root motion to Transform → apply → propagate → …
```

- The fixed pair is registered by a plugin in Icicle.Physics that needs both modules, next to `FootIk.Plugin` in `CliEnginePlugins.cs`. Icicle.Animation stays free of physics. It sits inside PhysicsSet, so existing Game systems with `before: PhysicsSetId` already run first.
- `prepare` reads `RootMotionStep` and combines the velocities itself. Do not write the result into `CharacterMove.velocity`: that field keeps its value between steps, so a partial `share` would compound.
- Yaw is multiplied into the character entity's rotation.
- For these Players `apply` samples at `time − speed × (step − accumulator)`, wrapped for loops. A slot that has just started, or a finished `once` clip, shows its own time.
- Fade weights should be taken back the same way, using `weightRate`. **[unverified]** that this is enough for controller-driven fades.
- With `height`, the step sets the jump flag, which gives exact Y and no gravity.
- `drive = character` with no CharacterController at or above the Player is an error.

One cost to document: parameters a Game sets in Update reach a `character` Player at the next fixed step. Set them in FixedUpdate to avoid the extra frame.

### 7.6 Editor

- The import inspector gets the `rootMotion` table.
- `RootMotion` appears in the Inspector from its schema.
- The clip preview shows the pose on the spot. A line for the travelled path is optional.

### 7.7 Rejected

| Alternative | Why not |
|---|---|
| One root track per Player (Godot) | In-place clips brake the character in a blend |
| Extract at run time | Touches the hot sampling path, layers and preview; the importer does it once |
| Hand travel over from PostUpdate | 48–150 mm of slide (section 3) |
| Move all animation to FixedUpdate | Every Player would show one step late for no gain |
| Detect travel automatically | A guess; fails on idles that drift |
| A third `none` drive | A Game can read `RootMotionStep` or leave the component off |
| Motion or distance matching | A different feature |

---

## 8. Recommended design: ragdoll **[proposal]**

### 8.1 Author's view

```toml
# on the Animation Player
[entities.components."icicle.Ragdoll"]
limp = false
friction = 3.0          # N m at every joint
blendOut = 0.3          # seconds back to the animation

# on left_leg
[entities.components."icicle.RagdollPart"]
from = [0.0, 0.0, 0.0]
to = [0.0, -0.39, 0.0]
radius = 0.075
mass = 8.0
axis = [1.0, 0.0, 0.0]
bendMin = -0.52
bendMax = 1.92
side = 0.61
twist = 0.44
```

```csharp
// fall
world.Set(figure, PhysicsComponents.Ragdoll, ragdoll with { Limp = true, Velocity = velocity + knock });
// get up: put the character where the body lies, then let go
var lying = RagdollPose.Root(world, figure);        // position, yaw, face up or down
world.Set(player, CoreComponents.Transform, at with { Translation = lying.Position + standing });
world.Set(figure, PhysicsComponents.Ragdoll, ragdoll with { Limp = false });
```

### 8.2 Components

| Component | Fields |
|---|---|
| `icicle.Ragdoll` | `limp`, `velocity` (start velocity of every part), `friction`, `blendOut`, `layers`, `mask` |
| `icicle.RagdollPart` | `from`, `to`, `radius`, `mass`, `axis`, `bendMin`, `bendMax`, `side`, `twist`, `rest` (rotation to the parent part when all angles are zero). Requires `Velocity` and `StepPoses` |
| `icicle.RagdollState` (derived) | `weight`, 1 while limp and fading to 0 |

- A part's parent is the nearest ancestor with a part. Exactly one part has none: the root part.
- `Velocity` on the parts keeps their motion in the World Hash, and lets bodies be rebuilt from the World.
- Errors: no part, two root parts, a mass or radius at or below zero, non-uniform scale.

### 8.3 Order

```
FixedUpdate   Game → ragdoll.sync → prepare → step → writeback → ragdoll.read → record
PostUpdate    … propagate → FootIk → TwoBoneIk → Fabrik → ragdoll.pose → VRM look-at → spring bones → interpolate
```

- **ragdoll.sync** creates bodies and joints from the shown pose when `limp` turns on, in Entity order, and removes them when it turns off. It lists the characters above limp Players, and `prepare` keeps those out of the Physics World.
- **ragdoll.read** turns body states into joint poses in `StepPoses`.
- **ragdoll.pose** interpolates by the accumulator, converts to local space, and writes rotations, plus the root part's translation. Joints without a part keep their animated local pose.
- On release, the last pose is converted once into local space under the Player's *new* place, then faded out. The body therefore does not jump when the character is moved, and does not lag when it starts walking.

### 8.4 Native additions

ABI version 4 → 5:

```c
IJ_JOINT_SWING_TWIST = 5u
IJ_JOINT_FLAG_BODIES_COLLIDE = 4u      /* default: joined bodies do not collide */

/* IjJointDesc grows from 88 to 128 bytes */
float normal_a[3];   /* 88  bend axis in body a */
float normal_b[3];   /* 100 */
float swing_bend;    /* 112 half angle about the normal */
float swing_side;    /* 116 half angle about the other axis */
float friction;      /* 120 N m */
uint32_t _pad0;      /* 124 */
```

- `axis_a` and `axis_b` carry the twist axes; `min_limit` and `max_limit` carry twist.
- The caller turns `axis_a` to the middle of the bend range, so `bendMin` and `bendMax` may be asymmetric. The prototype did this.
- Joint creation adds each body to the other's ignore list; destruction removes it. Two joints on one pair must count twice. The prototype used the same filter through a separate function, so tying it to the joint's lifetime is **[unverified]**.
- Store body ids in that list, not pointers, so a destroyed body cannot leave a dangling entry.
- Also touched: both bridges, `JoltAbiStructs.cs`, `BuildJoltWasm.sh` (add `SwingTwistConstraint.cpp`), and the static asserts. No new export is needed.

**Behaviour change:** bodies joined by any existing PhysicsJoint stop colliding with each other. No template or example uses PhysicsJoint; only tests do. **[read]**

### 8.5 Default limits for the build tool

Degrees; these are the values from experiment 2.

| Part | Bend min / max | Side | Twist |
|---|---|---|---|
| Torso | −20 / 30 | 20 | 20 |
| Head | −40 / 40 | 35 | 50 |
| Upper arm | −40 / 130 | 80 | 45 |
| Forearm | 0 / 140 | 0 | 10 |
| Thigh | −30 / 110 | 35 | 25 |
| Shin | −135 / 0 | 0 | 5 |

Capsule radius: from the mesh bounds when the joint has its own mesh, else 0.2–0.3 × bone length (Unity's ratios).

### 8.6 Editor

1. "Build ragdoll" on an Animation Player: adds parts with sizes, masses scaled to a total, and the limits above. Without it, eleven parts of ten fields are typed by hand.
2. Viewport drawing of capsules and limits for the selection. Nothing draws colliders or joints today.
3. Inspector fields come from the schema.

### 8.7 Rejected or left out

| Alternative | Why not |
|---|---|
| Allow RigidBody on child entities | Every animated frame would read as a teleport |
| Expose Jolt's `Ragdoll` or `SkeletonMapper` | They solve a skeleton-in-an-array problem we do not have |
| Hinge and point joints only | Godot's own tutorial says pins crumple |
| Reject contacts in a listener | Jolt calls it "a rather expensive time" (`ContactListener.h:85`) |
| `Stabilize` at run time | Changes authored masses; not needed for stability here |
| Start velocity from the last two poses | Needs a record for every character every frame, and depends on frame rate |
| Partial ragdoll, hit reactions, pose motors | Not needed for "a character can fall". The motor call worked and stayed deterministic in the prototype, so it can be added later |

---

## 9. Test plan

### Root motion

| Test | Pass when |
|---|---|
| Import split | Root track × remaining pose rebuilds the original root within 1 mm and 0.1° at 200 times |
| Import under −90° X and 0.01 scale | Same bound |
| 100 loops of a 1.42 m clip | 142 m ± 5 mm |
| Step longer than the clip | Whole cycles counted |
| Clip turning 90° while walking, 4 loops | Returns to the start within 5 mm |
| Same input at 30, 60, 144 fps and uneven frames | Character Transform bit-identical after the same number of fixed steps |
| Shown slide, uneven clip, 144 fps | ≤ 2 mm (measured 1.3) |
| 50/50 blend of 1.4 and 4.5 m/s clips | 2.95 m/s ± 1 % |
| Crossfade idle (in place) to walk with stick input | Velocity equals `game × (1 − share) + root` at every step |
| Wall for 2 s, then removed | No stored travel is released |
| Clip with height | Peak within 5 mm; gravity returns after the clip |
| `character` without a controller | Throws, naming the Player |

### Ragdoll

| Test | Pass when |
|---|---|
| ABI sizes and offsets, both bridges | Match |
| Fall and trip, 24 seeds | All asleep within 5 s (measured 3.1); joint stretch < 60 mm (36) |
| Limits at rest | Within 3° (measured 1.8°) |
| Joined capsules overlapping at rest | No contact events between them; with the flag set there are |
| Shown bone lengths while limp | Equal to the animated lengths within 0.01 mm |
| Native against WASM, 600 steps, 3 scenes | Same hash |
| Same run twice | Same World Hash |
| Turn on while running | No joint moves more than one step's travel in the first frame |
| Release after moving the character 1 m | Largest joint step at release < 5 mm; weight reaches 0 in `blendOut` |
| Own capsule | Never touches the parts while limp; stands again after release |
| Start with an arm inside a wall | All values finite; asleep within 5 s |
| Scale 1.2 (NightWatch) | Same bounds |
| Despawn while limp | Body and joint counts return to the start |

Use one statement per random draw in native test code (section 5.2).

---

## 10. Still open

1. **Root yaw in ThirdPerson.** The template turns `figure`, while the design turns `player`. A clip that turns works, but the two should not both be used in one game. Decide when a template first uses such a clip.
2. **Clip phase.** Blend trees do not line up the steps of walk and run. Root motion makes that easier to see. It is a separate feature.
3. **Editor rewind.** `Velocity` on the parts is enough to rebuild bodies, but not contact caches, so a restored ragdoll will not continue bit for bit. The rewind ticket must decide between snapshot and replay.
4. **Unreal internals** and Unity's default for `Joint.enableCollision` are not confirmed. Nothing here depends on them.
5. **Not measured:** starting inside geometry, moving platforms, and mobile cost.

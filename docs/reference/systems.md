# Systems

The Systems of the engine in the order they run, with every Plugin on. Written by a test from the engine itself, do not edit.

A System of a Game names them, or the Set in brackets, in `before:` and `after:`. Those without a mark also run in the Editor while nothing plays; *play* marks the others.

## icicle.first

| System | Reads | Writes | Switch |
| --- | --- | --- | --- |
| `icicle.applyAssetLoads` | the World | the World |  |
| `icicle.spawnSceneInstances` | the World | the World |  |
| `icicle.views.stepStart` | the World | the World |  |
| `icicle.input.drain` | `icicle.InputFrame`, `icicle.StepNumber` |  |  |
| `icicle.console.input` [`icicle.input.consume_first`] | the World | the World |  |
| `icicle.animation.endInvalidPreview` [`icicle.endPreview`] | the World | the World | `icicle.animation` |
| `icicle.tiles.sprites` [`icicle.generate`] | the World | the World |  |
| `icicle.audio.syncClock` *play* | `icicle.AudioRuntime`, `icicle.GameClock` |  | `icicle.audio` |
| `icicle.terrain.ground` [`icicle.generate`] | the World | the World | `icicle.terrain` |
| `icicle.plants.trunks` [`icicle.generate`] | the World | the World | `icicle.plants` |
| `icicle.tiles.colliders` [`icicle.generate`] | the World | the World | `icicle.physics.jolt` |
| `icicle.animation.ensureLayers` *play* | `icicle.AnimationController`, `icicle.Assets` |  | `icicle.animation` |
| `icicle.vrm.springBone.spawn` *play* | `icicle.AnimationTarget`, `icicle.Assets`, `icicle.Hierarchy`, `icicle.vrm.Model`, `icicle.vrm.SpringChain`, `icicle.vrm.SpringCollider`, `icicle.vrm.SpringJoint` |  | `icicle.vrm.materials` |
| `icicle.physics.collect` *play* | `added(icicle.CharacterController)`, `added(icicle.CharacterController2D)`, `added(icicle.Collider)`, `added(icicle.Collider2D)`, `added(icicle.ConvexHull)`, `added(icicle.HeightField)`, `added(icicle.PhysicsJoint)`, `added(icicle.RigidBody)`, `added(icicle.RigidBody2D)`, `icicle.physics.SyncState`, `removed(icicle.CharacterController)`, `removed(icicle.CharacterController2D)`, `removed(icicle.Collider)`, `removed(icicle.Collider2D)`, `removed(icicle.ConvexHull)`, `removed(icicle.HeightField)`, `removed(icicle.PhysicsJoint)`, `removed(icicle.RigidBody)`, `removed(icicle.RigidBody2D)` |  | `icicle.physics.jolt` |
| `icicle.ui.input` [`icicle.input.consume`] | the World | the World | `icicle.ui` |
| `icicle.input.step` *play* | `icicle.InputActions`, `icicle.InputFrame`, `icicle.InputState` |  |  |
| `icicle.net.seal` *play* | the World | the World | `icicle.net` |

## icicle.fixedUpdate

| System | Reads | Writes | Switch |
| --- | --- | --- | --- |
| `icicle.nav.step` *play* | `icicle.FixedTime`, `icicle.NavAgent`, `icicle.NavMesh` | `icicle.CharacterMove`, `icicle.NavAgentState`, `icicle.Transform` | `icicle.nav` |
| `icicle.physics.begin` *play* | `icicle.ConsoleValues`, `icicle.Gravity` | `icicle.physics.SyncState` | `icicle.physics.jolt` |
| `icicle.physics.volumes` [`icicle.physics.volume`] *play* | `icicle.CharacterController`, `icicle.CharacterController2D`, `icicle.Hierarchy`, `icicle.PhysicsVolume`, `icicle.Transform`, `icicle.Volume` | `icicle.physics.SyncState` | `icicle.physics.jolt` |
| `icicle.physics.blocking_volumes` [`icicle.physics`] *play* | `icicle.Volume` | `icicle.Collider`, `icicle.RigidBody` | `icicle.physics.jolt` |
| `icicle.animation.fixedBefore` [`icicle.physics`] *play* | `icicle.AnimationLayers`, `icicle.AnimationPlayer`, `icicle.FixedAnimation`, `icicle.RootMotion` |  | `icicle.rootMotion` |
| `icicle.animation.fixedController` [`icicle.physics`] *play* | `icicle.Assets`, `icicle.RootMotion`, `icicle.Time` | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationPlayer` | `icicle.rootMotion` |
| `icicle.animation.fixedAdvance` [`icicle.physics`] *play* | `icicle.AnimationController`, `icicle.Assets`, `icicle.RootMotion`, `icicle.Time` | `icicle.AnimationEvent`, `icicle.AnimationFinished`, `icicle.AnimationLayers`, `icicle.AnimationPlayer`, `icicle.RootMotionStep` | `icicle.rootMotion` |
| `icicle.physics.rootMotion` [`icicle.physics`] *play* | `icicle.ChildOf`, `icicle.FixedTime`, `icicle.RootMotion`, `icicle.RootMotionStep` | `icicle.Transform`, `icicle.physics.SyncState` | `icicle.rootMotion` |
| `icicle.ragdoll.sync` [`icicle.physics`] *play* | `icicle.CharacterController`, `icicle.ChildOf`, `icicle.Hierarchy`, `icicle.RagdollPart`, `icicle.Transform` | `icicle.PhysicsQueries`, `icicle.Ragdoll`, `icicle.StepPoses`, `icicle.Velocity`, `icicle.physics.SyncState`, `icicle.ragdoll.figures` | `icicle.ragdoll` |
| `icicle.water.float` [`icicle.physics`] *play* | the World | the World | `icicle.water` |
| `icicle.physics.prepare` [`icicle.physics`] *play* | `icicle.BlockingVolume`, `icicle.CharacterController`, `icicle.CharacterController2D`, `icicle.CharacterMove`, `icicle.CharacterMove2D`, `icicle.ChildOf`, `icicle.Collider`, `icicle.Collider2D`, `icicle.ConsoleValues`, `icicle.ConvexHull`, `icicle.ExternalForce`, `icicle.ExternalForce2D`, `icicle.FixedTime`, `icicle.Gravity`, `icicle.HeightField`, `icicle.PhysicsJoint`, `icicle.RigidBody`, `icicle.RigidBody2D`, `icicle.Transform`, `icicle.Velocity`, `icicle.Velocity2D`, `icicle.Volume` | `icicle.ExternalImpulse`, `icicle.ExternalImpulse2D`, `icicle.PhysicsHandle`, `icicle.PhysicsQueries`, `icicle.PhysicsWorld`, `icicle.physics.SyncState` | `icicle.physics.jolt` |
| `icicle.physics.step` [`icicle.physics`] *play* | `icicle.FixedTime`, `icicle.PhysicsSettings`, `icicle.physics.SyncState` | `icicle.PhysicsQueries`, `icicle.PhysicsWorld` | `icicle.physics.jolt` |
| `icicle.physics.writeback` [`icicle.physics`] *play* | `icicle.CharacterController`, `icicle.CharacterController2D`, `icicle.RigidBody`, `icicle.RigidBody2D` | `icicle.CharacterMove`, `icicle.CharacterMove2D`, `icicle.CharacterState`, `icicle.CharacterState2D`, `icicle.CollisionEnded`, `icicle.CollisionStarted`, `icicle.PhysicsQueries`, `icicle.PhysicsWorld`, `icicle.SensorEntered`, `icicle.SensorExited`, `icicle.Transform`, `icicle.Velocity`, `icicle.Velocity2D`, `icicle.physics.SyncState` | `icicle.physics.jolt` |
| `icicle.ragdoll.read` [`icicle.physics`] *play* | `icicle.physics.SyncState`, `icicle.ragdoll.figures` | `icicle.StepPoses`, `icicle.Velocity` | `icicle.ragdoll` |
| `icicle.physics.record` [`icicle.physics`] *play* | `icicle.CharacterController`, `icicle.CharacterController2D`, `icicle.RigidBody`, `icicle.RigidBody2D`, `icicle.Transform` | `icicle.StepPoses`, `icicle.physics.SyncState` | `icicle.physics.jolt` |

## icicle.update

| System | Reads | Writes | Switch |
| --- | --- | --- | --- |
| `icicle.particles.step` *play* | `icicle.Time` | `icicle.ParticleSystem` | `icicle.particles` |
| `icicle.cutscene.step` *play* | the World | the World | `icicle.cutscene` |
| `icicle.logic.evaluate` *play* | `icicle.Assets`, `icicle.Logic` |  | `icicle.logic` |
| `icicle.stateTree.step` *play* | the World | the World | `icicle.stateTree` |

## icicle.postUpdate

| System | Reads | Writes | Switch |
| --- | --- | --- | --- |
| `icicle.cutscene.figures` | the World | the World | `icicle.cutscene` |
| `icicle.animation.bind` [`icicle.animation`] *play* | `icicle.AnimationPlayer`, `icicle.ChildOf` | `icicle.AnimationTarget` | `icicle.animation` |
| `icicle.animation.controller` [`icicle.animation`] *play* | `icicle.Assets`, `icicle.RootMotion`, `icicle.Time` | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationPlayer` | `icicle.animation` |
| `icicle.animation.advance` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.RestPoses`, `icicle.RootMotion`, `icicle.Time` | `icicle.AnimationEvent`, `icicle.AnimationFinished`, `icicle.AnimationLayers`, `icicle.AnimationPlayer`, `icicle.RootMotionStep`, `icicle.Transform` | `icicle.animation` |
| `icicle.animation.apply.icicle.Transform` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.Transform` | `icicle.animation` |
| `icicle.animation.apply.icicle.MorphWeights` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.MorphWeights` | `icicle.animation` |
| `icicle.animation.apply.icicle.DirectionalLight` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.DirectionalLight` | `icicle.animation` |
| `icicle.animation.apply.icicle.PointLight` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.PointLight` | `icicle.animation` |
| `icicle.animation.apply.icicle.SpotLight` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.SpotLight` | `icicle.animation` |
| `icicle.animation.apply.icicle.SkyEnvironment` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.SkyEnvironment` | `icicle.animation` |
| `icicle.animation.apply.icicle.PostProcess` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.PostProcess` | `icicle.animation` |
| `icicle.animation.apply.icicle.ReflectionProbe` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.ReflectionProbe` | `icicle.animation` |
| `icicle.animation.apply.icicle.FogVolume` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.FogVolume` | `icicle.animation` |
| `icicle.animation.apply.icicle.Decal` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.Decal` | `icicle.animation` |
| `icicle.animation.apply.icicle.Sprite` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.Sprite` | `icicle.animation` |
| `icicle.animation.apply.icicle.vrm.Expressions` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.vrm.Expressions` | `icicle.animation` |
| `icicle.animation.apply.icicle.AudioSource` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.AudioSource` | `icicle.animation` |
| `icicle.animation.apply.icicle.Shot` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.Shot` | `icicle.animation` |
| `icicle.animation.apply.icicle.RagdollPart` [`icicle.animation`] *play* | `icicle.AnimationController`, `icicle.AnimationLayers`, `icicle.AnimationOverride`, `icicle.AnimationPlayer`, `icicle.AnimationTarget`, `icicle.Assets`, `icicle.FixedAnimation`, `icicle.FixedTime`, `icicle.RestPoses`, `icicle.RootMotion` | `icicle.RagdollPart` | `icicle.animation` |
| `icicle.cutscene.keys` | the World | the World | `icicle.cutscene` |
| `icicle.transform.propagate` [`icicle.transform`] | `icicle.ChildOf`, `icicle.Hierarchy`, `icicle.Transform` | `icicle.GlobalTransform` |  |
| `icicle.physics.footIk` [`icicle.pose`] *play* | `icicle.ChildOf`, `icicle.FootIk`, `icicle.GlobalTransform`, `icicle.PhysicsQueries` | `icicle.TwoBoneIk` | `icicle.footIk` |
| `icicle.ik.twoBone` [`icicle.pose`, `icicle.animation.limbs`] *play* | `icicle.ChildOf`, `icicle.Hierarchy`, `icicle.TwoBoneIk` | `icicle.GlobalTransform`, `icicle.Transform` | `icicle.animation` |
| `icicle.ik.fabrik` [`icicle.pose`, `icicle.animation.limbs`] *play* | `icicle.ChildOf`, `icicle.FabrikIk`, `icicle.Hierarchy` | `icicle.GlobalTransform`, `icicle.Transform` | `icicle.animation` |
| `icicle.ragdoll.pose` [`icicle.pose`, `icicle.animation.limbs`] *play* | `icicle.ChildOf`, `icicle.FixedTime`, `icicle.Hierarchy`, `icicle.StepPoses`, `icicle.Time` | `icicle.GlobalTransform`, `icicle.RagdollState`, `icicle.Transform`, `icicle.ragdoll.figures` | `icicle.ragdoll` |
| `icicle.vrm.lookAt` [`icicle.pose`] *play* | `icicle.AnimationTarget`, `icicle.Assets`, `icicle.ChildOf`, `icicle.Hierarchy`, `icicle.vrm.LookAt`, `icicle.vrm.Model` | `icicle.GlobalTransform`, `icicle.Transform`, `icicle.vrm.Expressions` | `icicle.vrm.materials` |
| `icicle.vrm.springBone.prepare` [`icicle.pose`] *play* | `icicle.ChildOf`, `icicle.GlobalTransform`, `icicle.vrm.SpringCollider`, `icicle.vrm.SpringJoint` | `icicle.vrm.SpringChain`, `icicle.vrm.SpringColliderWorld` | `icicle.vrm.materials` |
| `icicle.vrm.springBone` [`icicle.pose`] *play* | `icicle.ChildOf`, `icicle.Hierarchy`, `icicle.Time`, `icicle.vrm.SpringChain`, `icicle.vrm.SpringCollider`, `icicle.vrm.SpringColliderWorld` | `icicle.GlobalTransform`, `icicle.Transform`, `icicle.vrm.SpringJoint` | `icicle.vrm.materials` |
| `icicle.vrm.materials` *play* | `icicle.Hierarchy`, `icicle.MaterialOverrides`, `icicle.MeshRenderer`, `icicle.vrm.Expressions`, `icicle.vrm.Model` | `icicle.Assets` | `icicle.vrm.materials` |
| `icicle.vrm.materials.show` *play* | `icicle.vrm.Expressions`, `icicle.vrm.Model` | `icicle.Assets` | `icicle.vrm.materials` |
| `icicle.vrm.materials.preview` | `icicle.Hierarchy`, `icicle.MaterialOverrides`, `icicle.MeshRenderer`, `icicle.vrm.ExpressionPreview`, `icicle.vrm.Model` | `icicle.Assets` | `icicle.vrm.materials` |
| `icicle.physics.interpolate` [`icicle.transform`] *play* | `icicle.FixedTime`, `icicle.Hierarchy`, `icicle.StepPoses`, `icicle.Transform` | `icicle.GlobalTransform` | `icicle.physics.jolt` |
| `icicle.followCamera` [`icicle.transform`] *play* | the World | the World | `icicle.physics.jolt` |
| `icicle.volume.update` [`icicle.volume`] *play* | `icicle.GlobalTransform`, `icicle.Hierarchy`, `icicle.KillVolume`, `icicle.Time`, `icicle.Transform`, `icicle.TriggerVolume`, `icicle.Volume`, `icicle.VolumeOverlapState`, `icicle.VolumeTarget`, `icicle.VolumeVisits` | `icicle.VolumeEntered`, `icicle.VolumeExited`, `icicle.VolumeHazard`, `icicle.VolumeStayed` |  |
| `icicle.visibility.propagate` | `icicle.ChildOf`, `icicle.Visibility`, `removed(icicle.ChildOf)`, `removed(icicle.Visibility)` | `icicle.InheritedVisibility` |  |
| `icicle.sort2d.keys` | `icicle.GlobalTransform`, `icicle.Sorting`, `icicle.SortingLayers` | `icicle.SortKey` |  |
| `icicle.vrm.expressions` *play* | `icicle.AnimationTarget`, `icicle.Assets`, `icicle.Hierarchy`, `icicle.vrm.Expressions`, `icicle.vrm.Model` | `icicle.MorphWeights` | `icicle.vrm.materials` |
| `icicle.cutscene.camera` [`icicle.view`] | the World | the World | `icicle.cutscene` |
| `icicle.streaming.update` | the World | the World |  |
| `icicle.audio.step` [`icicle.audio`] *play* | `added(icicle.AudioSource)`, `icicle.Assets`, `icicle.AudioRuntime`, `icicle.GlobalTransform`, `icicle.Time` | `icicle.AudioFinished`, `icicle.AudioSource` | `icicle.audio` |
| `icicle.audio.hear` [`icicle.audio`] *play* | `icicle.AssetEvent`, `icicle.Assets`, `icicle.AudioFinished`, `icicle.AudioListener`, `icicle.AudioMixer`, `icicle.AudioRuntime`, `icicle.AudioSource`, `icicle.AudioVolume`, `icicle.ConsoleValues`, `icicle.GlobalTransform`, `icicle.Hierarchy`, `icicle.LocalPlayer`, `icicle.PlaySound`, `icicle.Time`, `icicle.Transform`, `icicle.Volume`, `removed(icicle.AudioSource)` |  | `icicle.audio` |

## icicle.last

| System | Reads | Writes | Switch |
| --- | --- | --- | --- |
| `icicle.storage.report` | `icicle.StepNumber`, `icicle.Storage` |  |  |

## icicle.extract

| System | Reads | Writes | Switch |
| --- | --- | --- | --- |
| `icicle.render.targets` | the World | the World |  |
| `icicle.views.extract` | the World | the World |  |
| `icicle.residency.sync` | the World | the World |  |
| `icicle.lighting.extract` | the World | the World |  |
| `icicle.decals.extract` | the World | the World |  |
| `icicle.sprite.extract` | the World | the World |  |
| `icicle.particles.extract` | the World | the World | `icicle.particles` |
| `icicle.plants.hide` | the World | the World | `icicle.plants` |
| `icicle.meshRenderer.extract` | the World | the World |  |
| `icicle.deform.extract` | the World | the World |  |
| `icicle.gi.extract` | the World | the World |  |
| `icicle.lightmap.extract` | the World | the World |  |
| `icicle.water.surface` | the World | the World | `icicle.water` |
| `icicle.plants.draw` | the World | the World | `icicle.plants` |
| `icicle.plants.wind` | the World | the World | `icicle.plants` |

## icicle.render

| System | Reads | Writes | Switch |
| --- | --- | --- | --- |
| `icicle.render.frame` | the World | the World |  |

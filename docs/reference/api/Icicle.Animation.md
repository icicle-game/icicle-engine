# Icicle.Animation

The types of `Icicle.Animation` that a Game uses. Written by a test from the comments in the sources, do not edit.

- [AnimationController](#animationcontroller): Drives the `AnimationPlayer` of its Entity by an Animation Graph.
- [AnimationEvent](#animationevent): Playback passed an event placed in an Animation Clip.
- [AnimationPlayer](#animationplayer): Plays up to four Animation Clips at once, each at a weight.
- [AnimationPlugin](#animationplugin): Registers `icicle.animationClip`, animation/skeleton components, bind/advance systems, dynamic per-component `icicle.animation.apply.<ComponentId>` systems during `Finish`, Edit Mode preview cleanup, and `animation.*` RPC methods.

## AnimationController

`struct AnimationController`

Drives the `AnimationPlayer` of its Entity by an Animation Graph.

Used in: FeatureGallery, NightWatch, ThirdPerson.

- `AssetHandle Graph`: The Animation Graph to run. Without one, the Animation Player plays on as it is.
- `bool Enabled`: Off, the graph stands still and the Animation Player plays on with the slots it has.
- `int StateIndex`: Index of the current state in the graph, written by the engine. -1 enters the default state in the next Step.
- `int NextStateIndex`: Index of the state a transition is fading to, written by the engine; -1 when no transition runs.
- `float StateTime`: Time spent in the current state, multiplied by the speed of the state. The engine writes it and compares it with exit times.
- `float TransitionTime`: Time since the running transition began, written by the engine.
- `float TransitionDuration`: Length of the running transition, written by the engine; 0 when none runs.
- `float Param0`: Value of the first parameter of the graph. A bool or trigger is on when it is not 0; a trigger returns to 0 when a transition uses it.
- `float Param1`: Value of the second parameter of the graph, as `AnimationController.Param0`.
- `float Param2`: Value of the third parameter of the graph, as `AnimationController.Param0`.
- `float Param3`: Value of the fourth parameter of the graph, as `AnimationController.Param0`.
- `float Param4`: Value of the fifth parameter of the graph, as `AnimationController.Param0`.
- `float Param5`: Value of the sixth parameter of the graph, as `AnimationController.Param0`.
- `float Param6`: Value of the seventh parameter of the graph, as `AnimationController.Param0`.
- `float Param7`: Value of the eighth parameter of the graph, as `AnimationController.Param0`.
- `uint SetParams`: Which parameters were set, one bit each, the lowest for Param0. One that is 0 and has no bit here starts at the default of the graph.
- `float GetParam(int index)`: The value of a parameter of the graph by its place there, from 0 to 7; throws for any other number.
- `AnimationController WithParam(int index, float value)`: These values with parameter `index` set, in `AnimationController.SetParams` too: a parameter set to 0 is 0, not its default.

## AnimationEvent

`struct AnimationEvent`

Playback passed an event placed in an Animation Clip. A slot or layer at weight 0 sends none.

Used in: FeatureGallery.

- `Entity Player`: The Entity with the AnimationPlayer or AnimationLayers that plays the clip.
- `AssetHandle Clip`: The Animation Clip that holds the event.
- `uint Slot`: Index of the slot that plays the clip, from 0 to 3 within its Layer.
- `uint Layer`: 0 for a slot of the AnimationPlayer, 1 to 3 for the layers of AnimationLayers, 4 for a clip that a Cutscene plays.
- `float Time`: Where the event is in the clip, in seconds.
- `FixedString64 Name`: Name of the event, as written in the clip.
- `FixedString64 Payload`: Free text of the event, as written in the clip; empty when it has none.
- `float Value`: Number of the event, as written in the clip; 0 when it has none.

## AnimationPlayer

`struct AnimationPlayer`

Plays up to four Animation Clips at once, each at a weight.

Used in: Benchmark, Crowd.

- `PerSlot<AssetHandle> Clip`: The Animation Clip of each slot. An empty slot plays nothing.
- `PerSlot<float> Time`: Position of each slot in its clip. The engine advances it by Speed; write it to jump.
- `PerSlot<float> Speed`: Playback rate of each slot: 1 is normal, 0 holds the pose, a negative value plays backwards.
- `PerSlot<float> Weight`: Share of each slot in the blend, relative to the other slots that drive the same property. At 0 the slot has no effect and sends no AnimationEvent.
- `PerSlot<float> WeightRate`: Change of Weight per second, for fades. A rising Weight stops at 1; a falling one that reaches 0 empties the slot.
- `PerSlot<AnimationWrap> Mode`: What each slot does when its clip ends.

## AnimationPlugin

`static class AnimationPlugin`

Registers `icicle.animationClip`, animation/skeleton components, bind/advance systems, dynamic per-component `icicle.animation.apply.<ComponentId>` systems during `Finish`, Edit Mode preview cleanup, and `animation.*` RPC methods.

Used in: FeatureGallery.

- `string AnimationSetId = "icicle.animation"`: The Systems of `CoreSchedules.PostUpdate` that write what Animation Clips drive: a System that changes an animated pose runs after it and before `TransformPlugin.TransformSetId`.
- `string LimbsSetId = "icicle.animation.limbs"`: The Systems that place limbs after the clips: what follows the finished figure, such as a gaze or swinging hair, runs after it.
- `string BindSystemId = "icicle.animation.bind"`
- `string EnsureLayersSystemId = "icicle.animation.ensureLayers"`
- `string ControllerSystemId = "icicle.animation.controller"`
- `string AdvanceSystemId = "icicle.animation.advance"`
- `string EndInvalidPreviewSystemId = "icicle.animation.endInvalidPreview"`
- `string TwoBoneIkSystemId = "icicle.ik.twoBone"`
- `string FabrikIkSystemId = "icicle.ik.fabrik"`
- `SystemSetDefinition AnimationSet`
- `SystemSetDefinition LimbsSet`
- `SystemDefinition BindSystem`
- `SystemDefinition EnsureLayersSystem`
- `SystemDefinition TwoBoneIkSystem`
- `SystemDefinition FabrikIkSystem`
- `SystemDefinition ControllerSystem`
- `SystemDefinition AdvanceSystem`
- `SystemDefinition EndInvalidPreviewSystem`
- `InspectionMethodDefinition PreviewMethod`
- `InspectionMethodDefinition ClearPreviewMethod`
- `InspectionMethodDefinition PreviewStateMethod`
- `InspectionMethodDefinition ClipChannelsMethod`
- `InspectionMethodDefinition ClipKeysMethod`
- `InspectionMethodDefinition AssignClipMethod`
- `InspectionMethodDefinition FindPlayerMethod`
- `PluginDefinition Instance`

# Icicle.Nature

The types of `Icicle.Nature` that a Game uses. Written by a test from the comments in the sources, do not edit.

- [Terrain](#terrain): Ground with hills and valleys, painted with the brush of the Viewport.
- [Water](#water): Fills the box of its Volume with water that has waves on top.

## Terrain

`struct Terrain`

Ground with hills and valleys, painted with the brush of the Viewport. Its Entity may be moved, but not turned or scaled. A static RigidBody and a Collider of the shape heightField beside it make it solid.

Used in: CliffGate.

- `AssetHandle Heights`: The heights of the ground, around the Entity in the middle. While another file loads, the old ground stays.
- `AssetHandle Material`: Material of the ground. Its texture coordinates count meters: a UV Scale of 0.25 repeats a texture every 4 m.

## Water

`struct Water`

Fills the box of its Volume with water that has waves on top. Rigid Bodies float in it and characters swim. The box lies level: it may only be turned around Y. Where two overlap, the higher surface counts. A PostProcess or a FogVolume on the same Entity is what it looks like from under the waves.

Used in: FeatureGallery.

- `float WaveHeight`: From the deepest trough to the highest crest of all waves together; 0 is a still pond.
- `float WaveLength`: Length of the longest waves; the others are shorter.
- `float WaveHeading`: Where the waves run, as an Entity that is turned that far around Y looks: 0 is along -Z.
- `Vector2 Flow`: The current along X and Z. It takes ripples, foam, bodies and characters with it.
- `Vector3 Color`: What deep water looks like in white light.
- `float Clarity`: How deep one looks into it: from this deep about a third of the light comes back.
- `float Foam`: How deep the water may be to foam at a shore; 0 is no foam.
- `static float DepthAt(World world, Vector3 position)`: How many meters `position` is under water now, with the waves as they stand; 0 where no Water is.

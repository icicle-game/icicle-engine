# Icicle.Particles

The types of `Icicle.Particles` that a Game uses. Written by a test from the comments in the sources, do not edit.

- [ForceFieldKind](#forcefieldkind): What a `ParticleForceField` does to particles.
- [ForceFieldShape](#forcefieldshape): Where a `ParticleForceField` works.
- [ParticleForceField](#particleforcefield): Pushes the particles of all Particle Systems that are inside its shape.
- [ParticleSimulator](#particlesimulator): GPU compute particle simulation arena and `icicle.particles.simulate` frame feature.
- [ParticleStepBuffer](#particlestepbuffer): What the Particle Systems do in this Step, and the bursts that the game asks for.
- [ParticleSystem](#particlesystem): Plays a VFX Effect where its Entity is.
- [PendingParticleBurst](#pendingparticleburst): One runtime burst queued via protocol or gameplay code.

## ForceFieldKind

`enum ForceFieldKind`

What a `ParticleForceField` does to particles.

Used in: Benchmark.

- `Wind`: Pushes along `ParticleForceField.Direction`.
- `Attractor`: Pulls toward the Entity.
- `Repulsor`: Pushes away from the Entity.
- `Vortex`: Swirls around the Entity, about the axis `ParticleForceField.Direction`.
- `Turbulence`: Stirs particles with noise that changes over time.

## ForceFieldShape

`enum ForceFieldShape`

Where a `ParticleForceField` works.

Used in: Benchmark.

- `Global`: Everywhere, at full strength.
- `Sphere`: Within `ParticleForceField.Radius` of the Entity.
- `Box`: In a box around the Entity that always lies along the world's axes.

## ParticleForceField

`struct ParticleForceField`

Pushes the particles of all Particle Systems that are inside its shape. At most 64 count at once.

Used in: Benchmark, FeatureGallery.

- `ForceFieldKind Kind`: Which way particles are pushed.
- `ForceFieldShape Shape`: Where the field works.
- `float Strength`: Acceleration in meters per second squared; below 0 it pushes the other way.
- `float Radius`: Radius of the `ForceFieldShape.Sphere` in meters. The Entity's scale does not change it.
- `float Falloff`: How the field weakens toward the edge of a `ForceFieldShape.Sphere` or `ForceFieldShape.Box`: 0 not at all, 1 evenly, more keeps it to the middle.
- `Vector3 Direction`: The way `ForceFieldKind.Wind` blows and the axis of a `ForceFieldKind.Vortex`, in the Entity's axes. Its length does not matter.
- `Vector3 HalfExtents`: Half the size of the `ForceFieldShape.Box` in meters along the world's axes. The Entity's rotation and scale do not change it.
- `float Frequency`: How fine `ForceFieldKind.Turbulence` is, per meter: the higher, the smaller the swirls.
- `bool Enabled`: Off, the field pushes nothing.

## ParticleSimulator

`class ParticleSimulator : IDisposable`

GPU compute particle simulation arena and `icicle.particles.simulate` frame feature.

Used in: Benchmark.

- `static int EmitterIndirectBytes = 64`
- `static int EmitterConfigBytes = 656`
- `static int MaxForceFields = 64`: The most `ParticleForceField`s that work at once; those beyond do nothing.
- `static int EmitterDispatchStride = 256`
- `static ShaderLibrary CommonLibrary`
- `static ShaderLibrary ComputeLibrary`
- `GpuSession Session`
- `IFrameFeature Feature`
- `int ActiveEmitterCount`
- `int TotalAllocatedCapacity`
- `ulong GpuBytes`
- `IGpuBuffer ParticlesBuffer`
- `IGpuBuffer ListsBuffer`
- `IGpuBuffer CountersBuffer`
- `IGpuBuffer IndirectBuffer`
- `IGpuBuffer ConfigsBuffer`
- `DepthHistoryTarget? DepthHistoryTarget`
- `ParticleSimulator(ParticleSimulatorOptions options)`
- `ParticleEmitterHandle Allocate(int requested)`: Throws `ArgumentOutOfRangeException` if the device or budget cannot accommodate `requested` particles.
- `void Free(ParticleEmitterHandle handle)`
- `void SetEmitter(ParticleEmitterHandle handle, ParticleEmitterFrameParams p)`
- `void SetDepthHistoryCamera(DepthHistoryCamera? camera)`
- `void SetForceFields(IReadOnlyList<ParticleForceFieldInput> fields)`
- `Task<ParticleCounterSnapshot> ReadCountersAsync(ParticleEmitterHandle handle)`
- `Task<ReadbackParticle[]> ReadParticlesAsync(ParticleEmitterHandle handle)`
- `Task ReadyAsync()`
- `void Dispose()`

## ParticleStepBuffer

`class ParticleStepBuffer : IResource<ParticleStepBuffer>`

What the Particle Systems do in this Step, and the bursts that the game asks for.

Used in: Benchmark.

- `int Count`
- `IReadOnlyList<ParticleStepCommand> Commands`
- `IReadOnlyList<PendingParticleBurst> PendingBursts`
- `void Reset()`
- `void Push(Entity entity, float prevTime, float nextTime, float dt, uint stepCount, uint resetNonce)`
- `void QueueBurst(PendingParticleBurst burst)`: Lets a `ParticleSystem` emit particles at once, on top of those that its effect emits.
- `PendingParticleBurst[] DrainBursts()`

## ParticleSystem

`struct ParticleSystem`

Plays a VFX Effect where its Entity is.

Used in: Benchmark.

- `AssetHandle Effect`: The VFX Effect to play; empty shows no particles.
- `bool Playing`: Off, time stands still for the effect and its particles stay where they are.
- `ParticleLoop Loop`: Whether Emitters start over at their end.
- `float PlaybackSpeed`: How fast time passes for the effect: 2 is twice as fast, 0 stands still.
- `uint Seed`: Picks a random variation; the same one always looks the same. 0 takes one from the Entity.
- `float EmissionScale`: Multiplies the steady rate at which Emitters emit; bursts stay as they are.
- `float Time`: Seconds the effect has played, which the engine counts up each Step. To start over, set it to 0 and change `ParticleSystem.ResetNonce`.
- `uint StepCount`: Steps the effect has played, counted by the engine. It varies the particles that other particles give off.
- `uint ResetNonce`: Any change to this number removes all living particles. It leaves `ParticleSystem.Time` as it is.

## PendingParticleBurst

`record struct PendingParticleBurst : IEquatable<PendingParticleBurst>`

One runtime burst queued via protocol or gameplay code.

Used in: Benchmark.

- `PendingParticleBurst(Entity Entity, object? Emitter, int Count)`: One runtime burst queued via protocol or gameplay code.
- `Entity Entity`: The Entity with the `ParticleSystem`.
- `object? Emitter`: The number of an Emitter in the effect, or its name; null for every one.
- `int Count`: How many particles each Emitter adds.

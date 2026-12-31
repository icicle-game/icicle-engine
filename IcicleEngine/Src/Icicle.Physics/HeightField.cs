using Icicle.Core;

namespace Icicle.Physics;

/// <summary>The value of <c>icicle.HeightField</c>: the ground of a <see cref="Collider"/> of the shape <see cref="ColliderShapeKind.HeightField"/>.</summary>
/// <param name="Heights">Null while it is loading, and as long the physics of the whole World stands still.</param>
public sealed record HeightField(TerrainField? Heights);

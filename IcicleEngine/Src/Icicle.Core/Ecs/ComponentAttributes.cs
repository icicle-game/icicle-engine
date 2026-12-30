namespace Icicle.Core;

/// <summary>Marks a <c>partial struct</c> for compile-time <see cref="ComponentDefinition{T}"/> generation.</summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
public sealed class IcicleComponentAttribute(string id) : Attribute
{
    public string Id { get; } = id;
    public int Version { get; set; } = 1;
    public bool Derived { get; set; }
    public bool SceneInstance { get; set; }
    public bool Track { get; set; }
}

/// <summary>Configures schema metadata and default value for a field on an <see cref="IcicleComponentAttribute"/> struct.</summary>
[AttributeUsage(AttributeTargets.Field, Inherited = false, AllowMultiple = false)]
public sealed class IcicleFieldAttribute : Attribute
{
    public string? Name { get; set; }
    public object? Default { get; set; }
    public double Min { get; set; } = double.NaN;
    public double Max { get; set; } = double.NaN;
    public string? AssetKind { get; set; }
    public bool Animatable { get; set; }
    public bool Rotation { get; set; }
}

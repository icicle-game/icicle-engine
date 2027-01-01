namespace Icicle.Core;

/// <summary>
/// Makes a <c>partial struct</c> a Component. Its fields are the fields of the schema, and a plain initial value is the
/// default: <c>public float Speed = 4.5f;</c>. The struct gains a <c>Definition</c> to register, and is itself what
/// Systems, <see cref="World"/> and <see cref="Commands"/> take.
/// </summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
public sealed class IcicleComponentAttribute(string id) : Attribute
{
    public string Id { get; } = id;
    public int Version { get; set; } = 1;

    /// <summary>Its icon in tools: the name of one in the font of the engine, such as <c>camera</c> or <c>rigid-body</c>.</summary>
    public string? Icon { get; set; }

    /// <summary>
    /// How much it says about what an Entity is: the Component with the highest rank gives the Entity its icon, and one with
    /// 0 never does. Those of the engine go from 5, of a Scene Instance, to 90, of a <c>Camera</c>.
    /// </summary>
    public int IconRank { get; set; }
    public bool Derived { get; set; }
    public bool SceneInstance { get; set; }

    /// <summary>Whether <see cref="Added{T}"/> and <see cref="Removed{T}"/> tell who gained and lost it.</summary>
    public bool Track { get; set; }

    /// <summary>The Components an Entity gains with this one.</summary>
    public Type[] Requires { get; set; } = [];
}

/// <summary>Makes a <c>partial struct</c> a Resource: one value for the whole World, with the same fields a Component may have.</summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
public sealed class IcicleResourceAttribute(string id) : Attribute
{
    public string Id { get; } = id;
    public int Version { get; set; } = 1;

    /// <summary>Whether it is part of the state of the game, so that saves and the World Hash hold it.</summary>
    public bool State { get; set; } = true;

    /// <summary>Whether it is another one at each player of a game for several. Left out, one that is state is the same for all, and any other is not.</summary>
    public bool Local { get; set; }
}

/// <summary>Makes a <c>partial struct</c> a Message, with the same fields a Component may have.</summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
public sealed class IcicleMessageAttribute(string id) : Attribute
{
    public string Id { get; } = id;

    /// <summary>Whether it is only heard or seen, so that in a game for several players one of them alone may be told.</summary>
    public bool Local { get; set; }
}

/// <summary>What the Inspector and the schema know of a field beside its type and initial value.</summary>
[AttributeUsage(AttributeTargets.Field, Inherited = false, AllowMultiple = false)]
public sealed class IcicleFieldAttribute : Attribute
{
    /// <summary>The name in files and the protocol; the field's own in camelCase otherwise.</summary>
    public string? Name { get; set; }

    /// <summary>The name the Inspector shows.</summary>
    public string? Label { get; set; }
    /// <summary>The unit that the Inspector shows beside the value, such as <c>m</c>. An angle is kept in <c>rad</c>, or <c>rad/s</c>, and the Inspector shows and takes degrees.</summary>
    public string? Unit { get; set; }
    /// <summary>
    /// The least value that Scenes, the Inspector and the Dev Console accept, none without it; a System that writes the field of
    /// a Component or Resource is not checked, one that sends a Message is.
    /// </summary>
    public double Min { get; set; } = double.NaN;
    /// <summary>
    /// The greatest value that Scenes, the Inspector and the Dev Console accept, none without it; a System that writes the field of
    /// a Component or Resource is not checked, one that sends a Message is.
    /// </summary>
    public double Max { get; set; } = double.NaN;

    /// <summary>The range of a slider: from, to and, when it has one, the step.</summary>
    public double[]? Slider { get; set; }

    /// <summary>Whether the vector is a linear RGB or RGBA color.</summary>
    public bool Color { get; set; }

    /// <summary>Whether the RGB of the color is multiplied by its alpha.</summary>
    public bool Premultiplied { get; set; }

    /// <summary>Whether files and the protocol hold the bool as the number 0 or 1.</summary>
    public bool AsNumber { get; set; }

    /// <summary>The kind of Asset an <see cref="AssetHandle"/> names. On a fixed string: an Asset that is only loaded when someone asks for it.</summary>
    public string? AssetKind { get; set; }

    /// <summary>The Registry kind of which a fixed string names an entry, such as <c>icicle.renderPath</c>: the Inspector offers those that are registered.</summary>
    public string? RegistryKind { get; set; }

    /// <summary>Whether a Message that names no Asset here is refused where it is sent.</summary>
    public bool Required { get; set; }

    /// <summary>Whether Animation Clips may drive it.</summary>
    public bool Animatable { get; set; }

    /// <summary>Whether Animation Clips drive it as a rotation.</summary>
    public bool Rotation { get; set; }

    /// <summary>Whether Animation Clips switch it from value to value without blending.</summary>
    public bool Discrete { get; set; }
}

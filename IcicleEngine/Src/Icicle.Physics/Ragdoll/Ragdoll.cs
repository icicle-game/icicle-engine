using System.Numerics;
using Icicle.Animation;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Lets the figure below this Entity fall down limp: physics then moves every Joint that has a <see cref="RagdollPart"/>. It belongs on the Animation Player.</summary>
[IcicleComponent("icicle.Ragdoll", Icon = "joint", Requires = [typeof(RagdollState)])]
public partial struct Ragdoll
{
    /// <summary>On, the figure falls and lies the way physics moves it, and a <see cref="CharacterController"/> above it takes no part in physics. Off, the figure goes back to its animation.</summary>
    public bool Limp;

    /// <summary>The speed along the axes of the world that every part gets once, on top of its own: how the figure moved before it fell, and the blow that felled it. It goes back to 0 once a limp figure has it.</summary>
    [IcicleField(Unit = "m/s")]
    public Vector3 Velocity;

    /// <summary>Newton meters with which every joint resists turning. A little lets the figure come to rest, a lot makes it stiff.</summary>
    [IcicleField(Min = 0)]
    public float Friction = 3f;

    /// <summary>How long the figure takes to go from the way it lay to its animation once <see cref="Limp"/> is off.</summary>
    [IcicleField(Min = 0, Unit = "s")]
    public float BlendOut = 0.3f;

    /// <summary>Bits of the groups the parts belong to, which the masks of Colliders and queries are compared with.</summary>
    public uint Layers = 1u;

    /// <summary>Bits of the groups the parts collide with.</summary>
    public uint Mask = PhysicsConstants.AllLayers;
}

/// <summary>
/// The capsule that stands for a Joint of a limp figure, and how far it may turn. A part hangs on the nearest Joint above it that is a part too;
/// one part has none, and the whole figure hangs on it.
/// </summary>
[IcicleComponent("icicle.RagdollPart", Icon = "joint", Requires = [typeof(Velocity), typeof(StepPoses)])]
public partial record struct RagdollPart
{
    /// <summary>Where the middle line of the capsule starts, in the space of the Joint.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 From;

    /// <summary>Where the middle line of the capsule ends, in the space of the Joint. The Joint turns around the direction from <see cref="From"/> to here when it twists.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 To = new(0f, 0.2f, 0f);

    /// <summary>Radius of the capsule.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float Radius = 0.05f;

    /// <summary>Kilograms. Parts that hang on each other hold best when one is not more than a few times as heavy as the other.</summary>
    [IcicleField(Min = 0)]
    public float Mass = 1f;

    /// <summary>The axis around which the Joint bends, in its own space: for a knee, from one side of the leg to the other.</summary>
    public Vector3 Axis = Vector3.UnitX;

    /// <summary>How far it bends one way from <see cref="Rest"/>: the least angle around <see cref="Axis"/>.</summary>
    [IcicleField(Min = -Math.PI, Max = Math.PI, Unit = "rad")]
    public float BendMin = -0.5f;

    /// <summary>How far it bends the other way from <see cref="Rest"/>: the largest angle around <see cref="Axis"/>.</summary>
    [IcicleField(Min = -Math.PI, Max = Math.PI, Unit = "rad")]
    public float BendMax = 0.5f;

    /// <summary>How far it swings to either side, square to the bend. 0 makes it a hinge, like a knee.</summary>
    [IcicleField(Min = 0, Max = Math.PI, Unit = "rad")]
    public float Side = 0.3f;

    /// <summary>How far it turns around its own length either way.</summary>
    [IcicleField(Min = 0, Max = Math.PI, Unit = "rad")]
    public float Twist = 0.3f;

    /// <summary>The rotation from which all angles count, relative to the part it hangs on. For the part that hangs on none, the one it has below the Ragdoll when the figure stands upright and looks along -Z.</summary>
    [IcicleField(Rotation = true)]
    public Quaternion Rest = Quaternion.Identity;
}

/// <summary>How much of a figure is limp now. The engine writes it, and a Game only reads it.</summary>
[IcicleComponent("icicle.RagdollState", Derived = true)]
public partial struct RagdollState
{
    /// <summary>1 while physics moves the figure, then down to 0 while it goes back to its animation.</summary>
    public float Weight;
}

/// <summary>Figures that fall limp and get up again, in an App that has both Physics and Animation.</summary>
public static class RagdollPlugin
{
    public static PluginDefinition Plugin { get; } = new(
        "icicle.ragdoll",
        icon: "joint",
        requires: [PhysicsPlugin.Instance, AnimationPlugin.Instance],
        register: [Ragdoll.Definition, RagdollPart.Definition, RagdollState.Definition, LimpFigures.Definition, RagdollSteps.SyncSystem, RagdollSteps.ReadSystem, RagdollSteps.PoseSystem],
        startSync: static (ctx, _) => ctx.World.SetResource(new LimpFigures()));
}

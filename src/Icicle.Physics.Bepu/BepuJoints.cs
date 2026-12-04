using System.Numerics;
using BepuPhysics;
using BepuPhysics.Constraints;
using BepuUtilities;
using Icicle.Core;

namespace Icicle.Physics.Bepu;

internal readonly record struct JointStructuralKey(
    PhysicsJointKind Kind,
    Entity BodyA,
    Entity BodyB,
    uint HandleA,
    uint HandleB,
    Vector3 AnchorA,
    Vector3 AnchorB,
    Vector3 AxisA,
    Vector3 AxisB,
    float MinLimit,
    float MaxLimit,
    float MotorMaxForce,
    float SpringFrequency,
    float SpringDamping,
    bool FixedToWorld);

internal sealed class JointEntry
{
    public required PhysicsJointKind Kind;
    public required Entity BodyA;
    public required Entity BodyB;
    public required BodyHandle BepuA;
    public required BodyHandle BepuB;
    public required Vector3 LocalOffsetA;
    public required Vector3 LocalOffsetB;
    public required Vector3 LocalAxisA;
    public required Vector3 LocalAxisB;
    public required Quaternion BasisA;
    public required Quaternion BasisB;
    public required SpringSettings MotorSpring;
    public required JointStructuralKey Key;
    public required List<ConstraintHandle> BaseConstraints;
    public ConstraintHandle? MotorConstraint;
    public float MotorTarget;
    public bool MotorPositionMode;
    public float MotorMaxForce;
}

internal sealed class BepuJoints(BepuPhysicsWorld owner)
{
    private static readonly SpringSettings RigidSpring = new(30f, 1f);
    private readonly BepuPhysicsWorld _owner = owner;
    private readonly Dictionary<Entity, JointEntry> _entries = [];

    public int Count => _entries.Count;
    public int BuildCount { get; private set; }

    public void OnBodyRemoving(Entity bodyEntity)
    {
        if (_entries.Count == 0) return;
        List<Entity>? toRemove = null;
        foreach (var (je, entry) in _entries)
        {
            if (entry.BodyA == bodyEntity || entry.BodyB == bodyEntity)
            {
                toRemove ??= [];
                toRemove.Add(je);
            }
        }
        if (toRemove is null) return;
        foreach (var je in toRemove) Remove(je);
    }

    public void Remove(Entity jointEntity)
    {
        if (!_entries.Remove(jointEntity, out var entry)) return;
        var solver = _owner.Simulation.Solver;
        foreach (var ch in entry.BaseConstraints)
        {
            if (solver.ConstraintExists(ch)) solver.Remove(ch);
        }
        if (entry.MotorConstraint is { } mc && solver.ConstraintExists(mc))
        {
            solver.Remove(mc);
        }
    }

    public bool Upsert(Entity jointEntity, in JointDesc desc)
    {
        if (!_owner.TryGetBodyRecord(desc.BodyB, out var recB))
        {
            Remove(jointEntity);
            return false;
        }

        BodyRecord recA = default;
        var hasRecA = false;
        if (!desc.FixedToWorld)
        {
            if (desc.BodyA == desc.BodyB || !_owner.TryGetBodyRecord(desc.BodyA, out recA))
            {
                Remove(jointEntity);
                return false;
            }
            hasRecA = true;
        }

        // Solver requires at least one dynamic body; static-static or kinematic-kinematic cannot move.
        var dynA = hasRecA && recA.Kind == RigidBodyKind.Dynamic;
        var dynB = recB.Kind == RigidBodyKind.Dynamic;
        if (!dynA && !dynB)
        {
            Remove(jointEntity);
            return false;
        }

        var effAnchorA = desc.AnchorA;
        var effAxisA = NormalizeAxis(desc.AxisA);
        var effAnchorB = desc.AnchorB - recB.HullCenter;
        var effAxisB = NormalizeAxis(desc.AxisB);

        var sim = _owner.Simulation;
        BodyHandle handleA;
        Vector3 posA;
        Quaternion rotA;
        if (desc.FixedToWorld)
        {
            handleA = _owner.WorldAnchor;
            posA = Vector3.Zero;
            rotA = Quaternion.Identity;
        }
        else if (recA.IsStatic)
        {
            var sPose = sim.Statics[recA.StaticHandle].Pose;
            handleA = _owner.WorldAnchor;
            posA = Vector3.Zero;
            rotA = Quaternion.Identity;
            effAnchorA = sPose.Position + Vector3.Transform(desc.AnchorA - recA.HullCenter, sPose.Orientation);
            effAxisA = NormalizeAxis(Vector3.Transform(effAxisA, sPose.Orientation));
        }
        else
        {
            handleA = recA.BodyHandle;
            var bPose = sim.Bodies[handleA].Pose;
            posA = bPose.Position;
            rotA = bPose.Orientation;
            effAnchorA = desc.AnchorA - recA.HullCenter;
        }

        BodyHandle handleB;
        Vector3 posB;
        Quaternion rotB;
        if (recB.IsStatic)
        {
            var sPose = sim.Statics[recB.StaticHandle].Pose;
            handleB = _owner.WorldAnchor;
            posB = Vector3.Zero;
            rotB = Quaternion.Identity;
            effAnchorB = sPose.Position + Vector3.Transform(desc.AnchorB - recB.HullCenter, sPose.Orientation);
            effAxisB = NormalizeAxis(Vector3.Transform(effAxisB, sPose.Orientation));
        }
        else
        {
            handleB = recB.BodyHandle;
            var bPose = sim.Bodies[handleB].Pose;
            posB = bPose.Position;
            rotB = bPose.Orientation;
        }

        var key = new JointStructuralKey(
            desc.Kind,
            desc.FixedToWorld ? Entity.None : desc.BodyA,
            desc.BodyB,
            hasRecA ? recA.Handle : 0u,
            recB.Handle,
            effAnchorA,
            effAnchorB,
            effAxisA,
            effAxisB,
            desc.MinLimit,
            desc.MaxLimit,
            desc.MotorMaxForce,
            desc.SpringFrequency,
            desc.SpringDamping,
            desc.FixedToWorld);

        if (_entries.TryGetValue(jointEntity, out var existing) && existing.Key == key)
        {
            if (BitConverter.SingleToInt32Bits(existing.MotorTarget) != BitConverter.SingleToInt32Bits(desc.MotorTarget) ||
                existing.MotorPositionMode != desc.MotorPositionMode)
            {
                ApplyMotorInPlace(existing, desc.MotorTarget, desc.MotorPositionMode);
            }
            return true;
        }

        Remove(jointEntity);

        var solver = sim.Solver;
        var baseList = new List<ConstraintHandle>(3);
        var limitSpring = desc.SpringFrequency > 0f
            ? new SpringSettings(desc.SpringFrequency, MathF.Max(0f, desc.SpringDamping))
            : RigidSpring;
        var motorSpring = desc.SpringFrequency > 0f
            ? limitSpring
            : new SpringSettings(20f, 1f);
        var relOri = QuaternionEx.Concatenate(rotB, QuaternionEx.Conjugate(rotA));
        QuaternionEx.Normalize(ref relOri);
        var basisA = BasisFromAxis(effAxisA, flipZ: false);
        var basisB = BasisFromAxis(effAxisB, flipZ: false);
        ConstraintHandle? motorHandle = null;

        switch (desc.Kind)
        {
            case PhysicsJointKind.Fixed:
            {
                var localOffset = effAnchorA - Vector3.Transform(effAnchorB, relOri);
                baseList.Add(solver.Add(handleA, handleB, new Weld
                {
                    LocalOffset = localOffset,
                    LocalOrientation = relOri,
                    SpringSettings = RigidSpring,
                }));
                break;
            }
            case PhysicsJointKind.Point:
            {
                baseList.Add(solver.Add(handleA, handleB, new BallSocket
                {
                    LocalOffsetA = effAnchorA,
                    LocalOffsetB = effAnchorB,
                    SpringSettings = RigidSpring,
                }));
                break;
            }
            case PhysicsJointKind.Distance:
            {
                if (desc.HasLimits)
                {
                    var minD = MathF.Max(0f, desc.MinLimit);
                    var maxD = MathF.Max(minD, desc.MaxLimit);
                    if (MathF.Abs(maxD - minD) < 1e-5f)
                    {
                        baseList.Add(solver.Add(handleA, handleB, new DistanceServo
                        {
                            LocalOffsetA = effAnchorA,
                            LocalOffsetB = effAnchorB,
                            TargetDistance = minD,
                            ServoSettings = ServoSettings.Default,
                            SpringSettings = limitSpring,
                        }));
                    }
                    else
                    {
                        baseList.Add(solver.Add(handleA, handleB, new DistanceLimit
                        {
                            LocalOffsetA = effAnchorA,
                            LocalOffsetB = effAnchorB,
                            MinimumDistance = minD,
                            MaximumDistance = maxD,
                            SpringSettings = limitSpring,
                        }));
                    }
                }
                else
                {
                    var worldA = posA + Vector3.Transform(effAnchorA, rotA);
                    var worldB = posB + Vector3.Transform(effAnchorB, rotB);
                    var initialDist = Vector3.Distance(worldA, worldB);
                    baseList.Add(solver.Add(handleA, handleB, new DistanceServo
                    {
                        LocalOffsetA = effAnchorA,
                        LocalOffsetB = effAnchorB,
                        TargetDistance = initialDist,
                        ServoSettings = ServoSettings.Default,
                        SpringSettings = limitSpring,
                    }));
                }
                break;
            }
            case PhysicsJointKind.Hinge:
            {
                baseList.Add(solver.Add(handleA, handleB, new Hinge
                {
                    LocalOffsetA = effAnchorA,
                    LocalHingeAxisA = effAxisA,
                    LocalOffsetB = effAnchorB,
                    LocalHingeAxisB = effAxisB,
                    SpringSettings = RigidSpring,
                }));
                if (desc.HasLimits)
                {
                    baseList.Add(solver.Add(handleA, handleB, new TwistLimit
                    {
                        LocalBasisA = basisA,
                        LocalBasisB = basisB,
                        MinimumAngle = desc.MinLimit,
                        MaximumAngle = desc.MaxLimit,
                        SpringSettings = limitSpring,
                    }));
                }
                if (desc.MotorMaxForce > 0f)
                {
                    motorHandle = AddHingeMotor(solver, handleA, handleB, effAxisA, effAxisB, desc.MotorTarget, desc.MotorMaxForce, desc.MotorPositionMode, motorSpring);
                }
                break;
            }
            case PhysicsJointKind.Slider:
            {
                baseList.Add(solver.Add(handleA, handleB, new PointOnLineServo
                {
                    LocalOffsetA = effAnchorA,
                    LocalOffsetB = effAnchorB,
                    LocalDirection = effAxisA,
                    ServoSettings = ServoSettings.Default,
                    SpringSettings = RigidSpring,
                }));
                baseList.Add(solver.Add(handleA, handleB, new AngularServo
                {
                    TargetRelativeRotationLocalA = relOri,
                    ServoSettings = ServoSettings.Default,
                    SpringSettings = RigidSpring,
                }));
                if (desc.HasLimits)
                {
                    baseList.Add(solver.Add(handleA, handleB, new LinearAxisLimit
                    {
                        LocalOffsetA = effAnchorA,
                        LocalOffsetB = effAnchorB,
                        LocalAxis = effAxisA,
                        MinimumOffset = desc.MinLimit,
                        MaximumOffset = desc.MaxLimit,
                        SpringSettings = limitSpring,
                    }));
                }
                if (desc.MotorMaxForce > 0f)
                {
                    motorHandle = AddSliderMotor(solver, handleA, handleB, effAnchorA, effAnchorB, effAxisA, desc.MotorTarget, desc.MotorMaxForce, desc.MotorPositionMode, motorSpring);
                }
                break;
            }
        }

        if (dynA) sim.Awakener.AwakenBody(handleA);
        if (dynB) sim.Awakener.AwakenBody(handleB);

        _entries[jointEntity] = new JointEntry
        {
            Kind = desc.Kind,
            BodyA = desc.FixedToWorld ? Entity.None : desc.BodyA,
            BodyB = desc.BodyB,
            BepuA = handleA,
            BepuB = handleB,
            LocalOffsetA = effAnchorA,
            LocalOffsetB = effAnchorB,
            LocalAxisA = effAxisA,
            LocalAxisB = effAxisB,
            BasisA = BasisFromAxis(effAxisA, flipZ: true),
            BasisB = BasisFromAxis(effAxisB, flipZ: true),
            MotorSpring = motorSpring,
            Key = key,
            BaseConstraints = baseList,
            MotorConstraint = motorHandle,
            MotorTarget = desc.MotorTarget,
            MotorPositionMode = desc.MotorPositionMode,
            MotorMaxForce = desc.MotorMaxForce,
        };
        BuildCount++;
        return true;
    }

    private void ApplyMotorInPlace(JointEntry entry, float target, bool positionMode)
    {
        if (entry.MotorMaxForce <= 0f) return;
        var sim = _owner.Simulation;
        var solver = sim.Solver;
        var modeChanged = entry.MotorPositionMode != positionMode;

        if (entry.Kind == PhysicsJointKind.Hinge)
        {
            if (modeChanged || !entry.MotorConstraint.HasValue)
            {
                if (entry.MotorConstraint is { } old && solver.ConstraintExists(old)) solver.Remove(old);
                entry.MotorConstraint = AddHingeMotor(solver, entry.BepuA, entry.BepuB, entry.LocalAxisA, entry.LocalAxisB, target, entry.MotorMaxForce, positionMode, entry.MotorSpring);
            }
            else if (positionMode)
            {
                solver.ApplyDescription(entry.MotorConstraint.Value, new TwistServo
                {
                    LocalBasisA = entry.BasisA,
                    LocalBasisB = entry.BasisB,
                    TargetAngle = target,
                    ServoSettings = new ServoSettings(float.MaxValue, 0f, entry.MotorMaxForce),
                    SpringSettings = entry.MotorSpring,
                });
            }
            else
            {
                solver.ApplyDescription(entry.MotorConstraint.Value, new AngularAxisMotor
                {
                    LocalAxisA = entry.LocalAxisA,
                    TargetVelocity = target,
                    Settings = new MotorSettings(entry.MotorMaxForce, 0f),
                });
            }
        }
        else if (entry.Kind == PhysicsJointKind.Slider)
        {
            if (modeChanged || !entry.MotorConstraint.HasValue)
            {
                if (entry.MotorConstraint is { } old && solver.ConstraintExists(old)) solver.Remove(old);
                entry.MotorConstraint = AddSliderMotor(solver, entry.BepuA, entry.BepuB, entry.LocalOffsetA, entry.LocalOffsetB, entry.LocalAxisA, target, entry.MotorMaxForce, positionMode, entry.MotorSpring);
            }
            else if (positionMode)
            {
                solver.ApplyDescription(entry.MotorConstraint.Value, new LinearAxisServo
                {
                    LocalOffsetA = entry.LocalOffsetA,
                    LocalOffsetB = entry.LocalOffsetB,
                    LocalPlaneNormal = entry.LocalAxisA,
                    TargetOffset = target,
                    ServoSettings = new ServoSettings(float.MaxValue, 0f, entry.MotorMaxForce),
                    SpringSettings = entry.MotorSpring,
                });
            }
            else
            {
                solver.ApplyDescription(entry.MotorConstraint.Value, new LinearAxisMotor
                {
                    LocalOffsetA = entry.LocalOffsetA,
                    LocalOffsetB = entry.LocalOffsetB,
                    LocalAxis = entry.LocalAxisA,
                    TargetVelocity = target,
                    Settings = new MotorSettings(entry.MotorMaxForce, 0f),
                });
            }
        }

        if (entry.BepuA != _owner.WorldAnchor && sim.Bodies.BodyExists(entry.BepuA)) sim.Awakener.AwakenBody(entry.BepuA);
        if (entry.BepuB != _owner.WorldAnchor && sim.Bodies.BodyExists(entry.BepuB)) sim.Awakener.AwakenBody(entry.BepuB);
        entry.MotorTarget = target;
        entry.MotorPositionMode = positionMode;
    }

    private static ConstraintHandle AddHingeMotor(
        Solver solver,
        BodyHandle a,
        BodyHandle b,
        Vector3 axisA,
        Vector3 axisB,
        float target,
        float maxForce,
        bool positionMode,
        SpringSettings spring)
    {
        if (positionMode)
        {
            return solver.Add(a, b, new TwistServo
            {
                LocalBasisA = BasisFromAxis(axisA, flipZ: true),
                LocalBasisB = BasisFromAxis(axisB, flipZ: true),
                TargetAngle = target,
                ServoSettings = new ServoSettings(float.MaxValue, 0f, maxForce),
                SpringSettings = spring,
            });
        }
        return solver.Add(a, b, new AngularAxisMotor
        {
            LocalAxisA = axisA,
            TargetVelocity = target,
            Settings = new MotorSettings(maxForce, 0f),
        });
    }

    private static ConstraintHandle AddSliderMotor(
        Solver solver,
        BodyHandle a,
        BodyHandle b,
        Vector3 offsetA,
        Vector3 offsetB,
        Vector3 axisA,
        float target,
        float maxForce,
        bool positionMode,
        SpringSettings spring)
    {
        if (positionMode)
        {
            return solver.Add(a, b, new LinearAxisServo
            {
                LocalOffsetA = offsetA,
                LocalOffsetB = offsetB,
                LocalPlaneNormal = axisA,
                TargetOffset = target,
                ServoSettings = new ServoSettings(float.MaxValue, 0f, maxForce),
                SpringSettings = spring,
            });
        }
        return solver.Add(a, b, new LinearAxisMotor
        {
            LocalOffsetA = offsetA,
            LocalOffsetB = offsetB,
            LocalAxis = axisA,
            TargetVelocity = target,
            Settings = new MotorSettings(maxForce, 0f),
        });
    }

    private static Vector3 NormalizeAxis(Vector3 v)
    {
        var len = v.Length();
        return float.IsFinite(len) && len >= 1e-6f ? v / len : Vector3.UnitY;
    }

    private static Quaternion BasisFromAxis(Vector3 axis, bool flipZ)
    {
        var z = flipZ ? -axis : axis;
        var reference = MathF.Abs(z.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var x = Vector3.Normalize(Vector3.Cross(reference, z));
        var y = Vector3.Cross(z, x);
        var mat = new Matrix4x4(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            z.X, z.Y, z.Z, 0f,
            0f, 0f, 0f, 1f);
        return BepuPhysicsWorld.NormalizeOrIdentity(Quaternion.CreateFromRotationMatrix(mat));
    }

    public void Clear()
    {
        var keys = _entries.Keys.ToArray();
        foreach (var k in keys) Remove(k);
    }
}

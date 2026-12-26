using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

public sealed record VrmMorphTargetBind(uint Node, int Index, float Weight);
public sealed record VrmMaterialColorBind(string Material, string Type, float[] TargetValue);
public sealed record VrmTextureTransformBind(string Material, float[] Scale, float[] Offset);

public sealed record VrmExpression(
    string Name,
    bool IsBinary,
    string OverrideMouth,
    string OverrideBlink,
    string OverrideLookAt,
    IReadOnlyList<VrmMorphTargetBind> MorphTargetBinds,
    IReadOnlyList<VrmMaterialColorBind> MaterialColorBinds,
    IReadOnlyList<VrmTextureTransformBind> TextureTransformBinds);

public readonly record struct VrmRangeMap(float InputMaxValue, float OutputScale);

public sealed record VrmLookAtConfig(
    string Type,
    Vector3 OffsetFromHeadBone,
    VrmRangeMap HorizontalInner,
    VrmRangeMap HorizontalOuter,
    VrmRangeMap VerticalDown,
    VrmRangeMap VerticalUp);

public sealed record VrmEyeRest(Vector4 Local, Vector4 Parent);
public sealed record VrmLookAtRest(Vector4 Head, VrmEyeRest? LeftEye = null, VrmEyeRest? RightEye = null);

public sealed record VrmSpringColliderDesc(uint? Node, string Shape, Vector3 Offset, Vector3 Tail, float Radius);
public sealed record VrmSpringJointDesc(uint? Node, float Stiffness, float GravityPower, Vector3 GravityDir, float DragForce, float HitRadius);
public sealed record VrmSpringDesc(IReadOnlyList<VrmSpringJointDesc> Joints, IReadOnlyList<int> ColliderGroups, uint? Center);

public sealed record VrmSpringBoneData(
    IReadOnlyList<VrmSpringColliderDesc> Colliders,
    IReadOnlyList<IReadOnlyList<int>> ColliderGroups,
    IReadOnlyList<VrmSpringDesc> Springs);

/// <summary>Decoded <c>icicle.vrm</c> avatar metadata: expressions, humanoid mapping, lookAt, and springBone chains.</summary>
public sealed record VrmModelData(
    IReadOnlyList<VrmExpression> Expressions,
    IReadOnlyDictionary<string, uint> Humanoid,
    VrmLookAtConfig LookAt,
    VrmLookAtRest? LookAtRest = null,
    VrmSpringBoneData? SpringBone = null);

/// <summary>VRM 1.0 components including expressions, lookAt, and SpringBone simulation.</summary>
public static class VrmComponents
{
    public const int MaxExpressions = 128;

    public static IReadOnlyList<string> PresetExpressions { get; } =
    [
        "happy", "angry", "sad", "relaxed", "surprised",
        "aa", "ih", "ou", "ee", "oh",
        "blink", "blinkLeft", "blinkRight",
        "lookUp", "lookDown", "lookLeft", "lookRight",
        "neutral",
    ];

    public static ComponentDefinition Expressions { get; } = ComponentDefinition.Define(
        "icicle.vrm.Expressions",
        ComponentSchema.Create(
            ("weights", FieldSchema.Array(FieldSchema.F32.Bounds(0, 1).Slider(0, 1), MaxExpressions).Animatable())));

    public static ComponentDefinition Model { get; } = ComponentDefinition.Define(
        "icicle.vrm.Model",
        ComponentSchema.Create(("vrm", FieldSchema.AssetRef("icicle.vrm"))),
        requires: [Expressions]);

    public static ComponentDefinition ExpressionPreview { get; } = ComponentDefinition.Define(
        "icicle.vrm.ExpressionPreview",
        ComponentSchema.Create(("weights", FieldSchema.Array(FieldSchema.F32, MaxExpressions))),
        derived: true);

    public static ComponentDefinition LookAt { get; } = ComponentDefinition.Define(
        "icicle.vrm.LookAt",
        ComponentSchema.Create(
            ("mode", FieldSchema.EnumOf("off", "entity", "point")),
            ("target", FieldSchema.EntityRef),
            ("point", FieldSchema.Vec3f)));

    public static ComponentDefinition SpringJoint { get; } = ComponentDefinition.Define(
        "icicle.vrm.SpringJoint",
        ComponentSchema.Create(
            ("next", FieldSchema.EntityRef),
            ("stiffness", FieldSchema.F32),
            ("gravityPower", FieldSchema.F32),
            ("gravityDir", FieldSchema.Vec3f.Default(new[] { 0f, -1f, 0f })),
            ("dragForce", FieldSchema.F32),
            ("hitRadius", FieldSchema.F32),
            ("tail", FieldSchema.Vec3f),
            ("prevTail", FieldSchema.Vec3f),
            ("rest", FieldSchema.Vec4f)));

    public static ComponentDefinition SpringChain { get; } = ComponentDefinition.Define(
        "icicle.vrm.SpringChain",
        ComponentSchema.Create(
            ("root", FieldSchema.EntityRef),
            ("model", FieldSchema.EntityRef),
            ("space", FieldSchema.EnumOf("world", "center")),
            ("center", FieldSchema.EntityRef),
            ("colliderGroups", FieldSchema.U32),
            ("status", FieldSchema.EnumOf("active", "duplicate", "nested", "invalid"))));

    public static ComponentDefinition SpringColliderWorld { get; } = ComponentDefinition.Define(
        "icicle.vrm.SpringColliderWorld",
        ComponentSchema.Create(
            ("from", FieldSchema.Vec3f),
            ("to", FieldSchema.Vec3f),
            ("radius", FieldSchema.F32)),
        derived: true);

    public static ComponentDefinition SpringCollider { get; } = ComponentDefinition.Define(
        "icicle.vrm.SpringCollider",
        ComponentSchema.Create(
            ("model", FieldSchema.EntityRef),
            ("groups", FieldSchema.U32),
            ("shape", FieldSchema.EnumOf("sphere", "capsule")),
            ("offset", FieldSchema.Vec3f),
            ("tail", FieldSchema.Vec3f),
            ("radius", FieldSchema.F32)),
        requires: [SpringColliderWorld]);
}

/// <summary>VRM 1.0 asset decoding, expression evaluation, look-at, and Verlet SpringBone solver.</summary>
public static class VrmPlugin
{
    private static readonly HashSet<string> ColorTypes = new(StringComparer.Ordinal)
    {
        "color", "emissionColor", "shadeColor", "matcapColor", "rimColor", "outlineColor",
    };

    private static readonly HashSet<string> MouthPresets = new(StringComparer.Ordinal) { "aa", "ih", "ou", "ee", "oh" };
    private static readonly HashSet<string> BlinkPresets = new(StringComparer.Ordinal) { "blink", "blinkLeft", "blinkRight" };
    private static readonly HashSet<string> LookAtPresets = new(StringComparer.Ordinal) { "lookUp", "lookDown", "lookLeft", "lookRight" };
    private static readonly int LookUpIndex = 13; // index of "lookUp" in PresetExpressions
    private const string LookAtName = "VRM LookAt";
    private const string SpringBoneName = "VRM Spring Bone";
    private static readonly int ModelVrmOff = VrmComponents.Model.Schema.GetField("vrm").WordOffset;
    private static readonly int ExprWeightsOff = VrmComponents.Expressions.Schema.GetField("weights").WordOffset;
    private static readonly int MorphWeightsOff = AnimationComponents.MorphWeights.Schema.GetField("weights").WordOffset;
    private static readonly int TargetIdOff = AnimationComponents.AnimationTarget.Schema.GetField("id").WordOffset;
    private static readonly int GtMatrixOff = CoreComponents.GlobalTransform.Schema.GetField("matrix").WordOffset;
    private static readonly int TxTransOff = CoreComponents.Transform.Schema.GetField("translation").WordOffset;
    private static readonly int LookAtModeOff = VrmComponents.LookAt.Schema.GetField("mode").WordOffset;
    private static readonly int LookAtTargetOff = VrmComponents.LookAt.Schema.GetField("target").WordOffset;
    private static readonly int LookAtPointOff = VrmComponents.LookAt.Schema.GetField("point").WordOffset;
    private static readonly int ColliderModelOff = VrmComponents.SpringCollider.Schema.GetField("model").WordOffset;
    private static readonly int ColliderGroupsOff = VrmComponents.SpringCollider.Schema.GetField("groups").WordOffset;
    private static readonly int ColliderShapeOff = VrmComponents.SpringCollider.Schema.GetField("shape").WordOffset;
    private static readonly int ColliderOffsetOff = VrmComponents.SpringCollider.Schema.GetField("offset").WordOffset;
    private static readonly int ColliderTailOff = VrmComponents.SpringCollider.Schema.GetField("tail").WordOffset;
    private static readonly int ColliderRadiusOff = VrmComponents.SpringCollider.Schema.GetField("radius").WordOffset;
    private static readonly int ColliderWorldFromOff = VrmComponents.SpringColliderWorld.Schema.GetField("from").WordOffset;
    private static readonly int ColliderWorldToOff = VrmComponents.SpringColliderWorld.Schema.GetField("to").WordOffset;
    private static readonly int ColliderWorldRadiusOff = VrmComponents.SpringColliderWorld.Schema.GetField("radius").WordOffset;
    private static readonly int ChainRootOff = VrmComponents.SpringChain.Schema.GetField("root").WordOffset;
    private static readonly int ChainModelOff = VrmComponents.SpringChain.Schema.GetField("model").WordOffset;
    private static readonly int ChainSpaceOff = VrmComponents.SpringChain.Schema.GetField("space").WordOffset;
    private static readonly int ChainCenterOff = VrmComponents.SpringChain.Schema.GetField("center").WordOffset;
    private static readonly int ChainGroupsOff = VrmComponents.SpringChain.Schema.GetField("colliderGroups").WordOffset;
    private static readonly int ChainStatusOff = VrmComponents.SpringChain.Schema.GetField("status").WordOffset;
    private static readonly int JointNextOff = VrmComponents.SpringJoint.Schema.GetField("next").WordOffset;
    private static readonly int JointStiffnessOff = VrmComponents.SpringJoint.Schema.GetField("stiffness").WordOffset;
    private static readonly int JointGravityPowerOff = VrmComponents.SpringJoint.Schema.GetField("gravityPower").WordOffset;
    private static readonly int JointGravityDirOff = VrmComponents.SpringJoint.Schema.GetField("gravityDir").WordOffset;
    private static readonly uint[] JointGravityDirMask = VrmComponents.SpringJoint.Schema.GetField("gravityDir").Field.Mask!;
    private static readonly int JointDragForceOff = VrmComponents.SpringJoint.Schema.GetField("dragForce").WordOffset;
    private static readonly int JointHitRadiusOff = VrmComponents.SpringJoint.Schema.GetField("hitRadius").WordOffset;
    private static readonly int JointTailOff = VrmComponents.SpringJoint.Schema.GetField("tail").WordOffset;
    private static readonly int JointPrevTailOff = VrmComponents.SpringJoint.Schema.GetField("prevTail").WordOffset;
    private static readonly int JointRestOff = VrmComponents.SpringJoint.Schema.GetField("rest").WordOffset;
    private static readonly int TimeDtOff = CoreResources.Time.Schema.GetField("dt").WordOffset;
    private static readonly string[] ChainStatusNames = ["active", "duplicate", "nested", "invalid"];

    private const uint LookAtModeEntity = 1u;
    private const uint LookAtModePoint = 2u;
    private const uint ColliderShapeCapsule = 1u;
    private const uint ChainSpaceCenter = 1u;
    private const uint ChainStatusActive = 0u;
    private const uint ChainStatusDuplicate = 1u;
    private const uint ChainStatusNested = 2u;
    private const uint ChainStatusInvalid = 3u;

    private sealed class ExprScratch
    {
        public readonly Dictionary<uint, Entity> TargetsById = [];
    }

    [ThreadStatic]
    private static ExprScratch? t_exprScratch;

    public static AssetKindDefinition VrmKind { get; } = AssetKindDefinition.DefineSync(
        "icicle.vrm",
        DecodeVrm,
        look: new AssetLook("VRM", "avatar", "mesh"),
        describe: static model =>
        {
            var hum = new JsonObject();
            foreach (var (k, v) in model.Humanoid) hum[k] = v;
            return new JsonObject
            {
                ["expressions"] = JsonUtil.StringArray(model.Expressions.Select(static e => e.Name)),
                ["humanoid"] = hum,
                ["lookAt"] = new JsonObject { ["type"] = model.LookAt.Type },
            };
        });

    private static VrmModelData DecodeVrm(byte[] bytes, AssetContext ctx)
    {
        var raw = JsonNode.Parse(Encoding.UTF8.GetString(bytes)) as JsonObject
            ?? throw new FormatException("VRM asset must be a JSON object.");
        var nodes = raw["nodes"] as JsonArray ?? new JsonArray();
        var materials = raw["materials"] as JsonArray ?? new JsonArray();

        uint? TargetOf(JsonNode? nodeIdx)
        {
            if (!JsonSchemaValidator.TryGetInt64(nodeIdx, out var i) || i < 0 || i >= nodes.Count) return null;
            return JsonSchemaValidator.TryGetString(nodes[(int)i], out var s) ? AnimationCodec.TargetId(s) : null;
        }

        string? MaterialOf(JsonNode? matIdx)
        {
            if (!JsonSchemaValidator.TryGetInt64(matIdx, out var i) || i < 0 || i >= materials.Count) return null;
            return JsonSchemaValidator.TryGetString(materials[(int)i], out var s) ? s : null;
        }

        var vrmRoot = raw["VRMC_vrm"] as JsonObject;
        var exprRoot = vrmRoot?["expressions"] as JsonObject;
        var presetObj = exprRoot?["preset"] as JsonObject;
        var customObj = exprRoot?["custom"] as JsonObject;

        var presetSet = new HashSet<string>(VrmComponents.PresetExpressions, StringComparer.Ordinal);
        var names = new List<string>(VrmComponents.PresetExpressions);
        if (customObj is not null)
        {
            foreach (var (k, _) in customObj)
            {
                if (!presetSet.Contains(k)) names.Add(k);
            }
        }
        if (names.Count > VrmComponents.MaxExpressions)
            ctx.Warn($"{names.Count} Expressions; kept the first {VrmComponents.MaxExpressions}.");

        static string ParseOverride(JsonNode? n) =>
            JsonSchemaValidator.TryGetString(n, out var s) && s is "block" or "blend" ? s : "none";

        var exprCount = Math.Min(names.Count, VrmComponents.MaxExpressions);
        var expressions = new List<VrmExpression>(exprCount);
        for (var i = 0; i < exprCount; i++)
        {
            var name = names[i];
            var eObj = (presetSet.Contains(name) ? presetObj?[name] : customObj?[name]) as JsonObject;
            var isBinary = JsonSchemaValidator.TryGetBool(eObj?["isBinary"], out var b) && b;
            var morphBinds = new List<VrmMorphTargetBind>();
            if (eObj?["morphTargetBinds"] is JsonArray mbArr)
            {
                foreach (var item in mbArr)
                {
                    if (item is not JsonObject bo) continue;
                    var node = TargetOf(bo["node"]);
                    var idx = JsonSchemaValidator.TryGetInt64(bo["index"], out var iv) ? (int)iv : -1;
                    if (!node.HasValue || idx < 0 || idx >= VrmComponents.MaxExpressions)
                    {
                        ctx.Warn($"Expression \"{name}\" binds Morph Target {idx}, which is not imported; ignored.");
                        continue;
                    }
                    var w = JsonSchemaValidator.TryGetDouble(bo["weight"], out var wv) ? (float)wv : 0f;
                    morphBinds.Add(new VrmMorphTargetBind(node.Value, idx, w));
                }
            }

            var colorBinds = new List<VrmMaterialColorBind>();
            if (eObj?["materialColorBinds"] is JsonArray cbArr)
            {
                foreach (var item in cbArr)
                {
                    if (item is not JsonObject bo) continue;
                    var mat = MaterialOf(bo["material"]);
                    var type = JsonSchemaValidator.TryGetString(bo["type"], out var ts) ? ts : string.Empty;
                    if (mat is null || !ColorTypes.Contains(type))
                    {
                        ctx.Warn($"Expression \"{name}\" has invalid materialColorBind; ignored.");
                        continue;
                    }
                    colorBinds.Add(new VrmMaterialColorBind(mat, type, ReadFloatArray(bo["targetValue"], [0f, 0f, 0f, 0f])));
                }
            }

            var texBinds = new List<VrmTextureTransformBind>();
            if (eObj?["textureTransformBinds"] is JsonArray tbArr)
            {
                foreach (var item in tbArr)
                {
                    if (item is not JsonObject bo) continue;
                    var mat = MaterialOf(bo["material"]);
                    if (mat is null)
                    {
                        ctx.Warn($"Expression \"{name}\" has invalid textureTransformBind; ignored.");
                        continue;
                    }
                    texBinds.Add(new VrmTextureTransformBind(
                        mat,
                        ReadFloatArray(bo["scale"], [1f, 1f]),
                        ReadFloatArray(bo["offset"], [0f, 0f])));
                }
            }

            expressions.Add(new VrmExpression(
                name,
                isBinary,
                ParseOverride(eObj?["overrideMouth"]),
                ParseOverride(eObj?["overrideBlink"]),
                ParseOverride(eObj?["overrideLookAt"]),
                morphBinds,
                colorBinds,
                texBinds));
        }

        var humanoid = new Dictionary<string, uint>(StringComparer.Ordinal);
        if (vrmRoot?["humanoid"]?["humanBones"] is JsonObject hbObj)
        {
            foreach (var (bone, bNode) in hbObj)
            {
                var target = TargetOf((bNode as JsonObject)?["node"]);
                if (target.HasValue) humanoid[bone] = target.Value;
            }
        }

        var lookObj = vrmRoot?["lookAt"] as JsonObject;
        var lookType = JsonSchemaValidator.TryGetString(lookObj?["type"], out var lt) && lt == "expression" ? "expression" : "bone";
        var defaultScale = lookType == "bone" ? 10f : 1f;
        VrmRangeMap ParseRange(JsonNode? rn)
        {
            var ro = rn as JsonObject;
            var inMax = JsonSchemaValidator.TryGetDouble(ro?["inputMaxValue"], out var im) ? (float)im : 90f;
            var outSc = JsonSchemaValidator.TryGetDouble(ro?["outputScale"], out var os) ? (float)os : defaultScale;
            return new VrmRangeMap(inMax, outSc);
        }
        var lookAt = new VrmLookAtConfig(
            lookType,
            ReadVec3(lookObj?["offsetFromHeadBone"], Vector3.Zero),
            ParseRange(lookObj?["rangeMapHorizontalInner"]),
            ParseRange(lookObj?["rangeMapHorizontalOuter"]),
            ParseRange(lookObj?["rangeMapVerticalDown"]),
            ParseRange(lookObj?["rangeMapVerticalUp"]));

        VrmLookAtRest? lookAtRest = null;
        if (raw["lookAtRest"] is JsonObject lrObj && TryReadVec4(lrObj["head"], out var headRest))
        {
            VrmEyeRest? ReadEye(JsonNode? en) =>
                en is JsonObject eo && TryReadVec4(eo["local"], out var loc) && TryReadVec4(eo["parent"], out var par)
                    ? new VrmEyeRest(loc, par)
                    : null;
            lookAtRest = new VrmLookAtRest(headRest, ReadEye(lrObj["leftEye"]), ReadEye(lrObj["rightEye"]));
        }

        VrmSpringBoneData? springBone = null;
        if (raw["VRMC_springBone"] is JsonObject sbObj)
        {
            var cgArr = sbObj["colliderGroups"] as JsonArray ?? new JsonArray();
            if (cgArr.Count > 32)
                ctx.Warn($"{cgArr.Count} Spring Bone collider groups; springs collide with the first 32 only.");

            var colliders = new List<VrmSpringColliderDesc>();
            if (sbObj["colliders"] is JsonArray cArr)
            {
                foreach (var item in cArr)
                {
                    if (item is not JsonObject co) continue;
                    var shapeObj = co["shape"] as JsonObject;
                    var cap = shapeObj?["capsule"] as JsonObject;
                    var sph = shapeObj?["sphere"] as JsonObject;
                    var active = cap ?? sph;
                    colliders.Add(new VrmSpringColliderDesc(
                        TargetOf(co["node"]),
                        cap is not null ? "capsule" : "sphere",
                        ReadVec3(active?["offset"], Vector3.Zero),
                        ReadVec3(cap?["tail"], Vector3.Zero),
                        JsonSchemaValidator.TryGetDouble(active?["radius"], out var rad) ? (float)rad : 0f));
                }
            }

            var groups = new List<IReadOnlyList<int>>(Math.Min(cgArr.Count, 32));
            for (var gi = 0; gi < Math.Min(cgArr.Count, 32); gi++)
            {
                var ids = new List<int>();
                if ((cgArr[gi] as JsonObject)?["colliders"] is JsonArray ga)
                {
                    foreach (var g in ga)
                    {
                        if (JsonSchemaValidator.TryGetInt64(g, out var idx)) ids.Add((int)idx);
                    }
                }
                groups.Add(ids);
            }

            var springs = new List<VrmSpringDesc>();
            if (sbObj["springs"] is JsonArray sArr)
            {
                foreach (var item in sArr)
                {
                    if (item is not JsonObject so) continue;
                    var joints = new List<VrmSpringJointDesc>();
                    if (so["joints"] is JsonArray jArr)
                    {
                        foreach (var ji in jArr)
                        {
                            if (ji is not JsonObject jo) continue;
                            joints.Add(new VrmSpringJointDesc(
                                TargetOf(jo["node"]),
                                JsonSchemaValidator.TryGetDouble(jo["stiffness"], out var st) ? (float)st : 1f,
                                JsonSchemaValidator.TryGetDouble(jo["gravityPower"], out var gp) ? (float)gp : 0f,
                                ReadVec3(jo["gravityDir"], new Vector3(0f, -1f, 0f)),
                                JsonSchemaValidator.TryGetDouble(jo["dragForce"], out var df) ? (float)df : 0.5f,
                                JsonSchemaValidator.TryGetDouble(jo["hitRadius"], out var hr) ? (float)hr : 0f));
                        }
                    }
                    var sg = new List<int>();
                    if (so["colliderGroups"] is JsonArray sga)
                    {
                        foreach (var g in sga)
                        {
                            if (JsonSchemaValidator.TryGetInt64(g, out var idx)) sg.Add((int)idx);
                        }
                    }
                    springs.Add(new VrmSpringDesc(joints, sg, TargetOf(so["center"])));
                }
            }

            springBone = new VrmSpringBoneData(colliders, groups, springs);
        }

        return new VrmModelData(expressions, humanoid, lookAt, lookAtRest, springBone);
    }

    /// <summary>Evaluates VRM 1.0 expression weights applying <c>isBinary</c> and mouth/blink/lookAt override suppression.</summary>
    public static float[] EvaluateExpressions(VrmModelData model, ReadOnlySpan<float> inputWeights)
    {
        var output = new float[model.Expressions.Count];
        EvaluateExpressions(model, inputWeights, output);
        return output;
    }

    internal static int EvaluateExpressions(VrmModelData model, ReadOnlySpan<float> inputWeights, Span<float> output)
    {
        var count = model.Expressions.Count;
        for (var i = 0; i < count; i++)
        {
            var raw = i < inputWeights.Length ? Math.Clamp(inputWeights[i], 0f, 1f) : 0f;
            output[i] = model.Expressions[i].IsBinary ? (raw > 0.5f ? 1f : 0f) : raw;
        }

        static int CategoryOf(string name) =>
            MouthPresets.Contains(name) ? 0 :
            BlinkPresets.Contains(name) ? 1 :
            LookAtPresets.Contains(name) ? 2 : -1;

        var fMouth = 1.0;
        var fBlink = 1.0;
        var fLook = 1.0;
        for (var i = 0; i < count; i++)
        {
            var e = model.Expressions[i];
            var w = output[i];
            var cat = CategoryOf(e.Name);
            if (cat != 0) fMouth -= e.OverrideMouth == "block" ? (w > 0f ? 1.0 : 0.0) : e.OverrideMouth == "blend" ? w : 0.0;
            if (cat != 1) fBlink -= e.OverrideBlink == "block" ? (w > 0f ? 1.0 : 0.0) : e.OverrideBlink == "blend" ? w : 0.0;
            if (cat != 2) fLook -= e.OverrideLookAt == "block" ? (w > 0f ? 1.0 : 0.0) : e.OverrideLookAt == "blend" ? w : 0.0;
        }

        for (var i = 0; i < count; i++)
        {
            var e = model.Expressions[i];
            var factor = CategoryOf(e.Name) switch
            {
                0 => Math.Max(fMouth, 0.0),
                1 => Math.Max(fBlink, 0.0),
                2 => Math.Max(fLook, 0.0),
                _ => 1.0,
            };
            var w = (float)(output[i] * factor);
            output[i] = e.IsBinary && w < 1f ? 0f : w;
        }
        return count;
    }

    public static void SetExpression(World world, Entity root, string presetName, float weight)
    {
        var idx = -1;
        for (var i = 0; i < VrmComponents.PresetExpressions.Count; i++)
        {
            if (string.Equals(VrmComponents.PresetExpressions[i], presetName, StringComparison.Ordinal)) { idx = i; break; }
        }
        if (idx < 0) throw new ArgumentOutOfRangeException(nameof(presetName), $"Unknown VRM preset expression \"{presetName}\".");
        var rec = world.Get(root, VrmComponents.Expressions);
        var weights = rec is not null ? AnimationCodec.ToFloatArray(rec["weights"]!) : new float[VrmComponents.MaxExpressions];
        weights[idx] = Math.Clamp(weight, 0f, 1f);
        world.Insert(root, VrmComponents.Expressions.Init(("weights", AnimationCodec.BoxArray(weights))));
    }

    private static Dictionary<uint, Dictionary<int, float>> ComputeMorphBinds(VrmModelData model, ReadOnlySpan<float> weights)
    {
        var eval = EvaluateExpressions(model, weights);
        var sums = new Dictionary<uint, Dictionary<int, float>>();
        for (var i = 0; i < model.Expressions.Count; i++)
        {
            foreach (var b in model.Expressions[i].MorphTargetBinds)
            {
                if (!sums.TryGetValue(b.Node, out var nodeMap))
                {
                    nodeMap = [];
                    sums[b.Node] = nodeMap;
                }
                nodeMap[b.Index] = nodeMap.GetValueOrDefault(b.Index) + b.Weight * eval[i];
            }
        }
        return sums;
    }

    private static uint GroupBits(IEnumerable<int> groups)
    {
        var mask = 0u;
        foreach (var g in groups)
        {
            if (g is >= 0 and < 32) mask |= 1u << g;
        }
        return mask;
    }

    private static float MapRange(double angleDeg, VrmRangeMap range)
    {
        var max = Math.Max((double)range.InputMaxValue, 0.001);
        return (float)((Math.Min(Math.Abs(angleDeg), max) / max) * range.OutputScale);
    }

    private static Vector4 YawPitch(double yawDeg, double pitchDeg)
    {
        var y = yawDeg * Math.PI / 360.0;
        var p = pitchDeg * Math.PI / 360.0;
        double sy = Math.Sin(y), cy = Math.Cos(y), sp = Math.Sin(p), cp = Math.Cos(p);
        return new Vector4((float)(cy * sp), (float)(sy * cp), (float)(-sy * sp), (float)(cy * cp));
    }

    private static Vector4 InverseUnitQuat(Vector4 q) => new(-q.X, -q.Y, -q.Z, q.W);

    private static Vector3 ApplyMatrix(ReadOnlySpan<float> m, Vector3 v) => new(
        m[0] * v.X + m[1] * v.Y + m[2] * v.Z + m[3],
        m[4] * v.X + m[5] * v.Y + m[6] * v.Z + m[7],
        m[8] * v.X + m[9] * v.Y + m[10] * v.Z + m[11]);

    // shortcut: inverting by transpose assumes rotation and uniform scale; non-uniform scale skews swing.
    private static Vector3 ApplyInverseMatrix(ReadOnlySpan<float> m, Vector3 p)
    {
        var dx = p.X - m[3];
        var dy = p.Y - m[7];
        var dz = p.Z - m[11];
        var s = m[0] * m[0] + m[4] * m[4] + m[8] * m[8];
        if (s <= 1e-12f) s = 1f;
        return new Vector3(
            (m[0] * dx + m[4] * dy + m[8] * dz) / s,
            (m[1] * dx + m[5] * dy + m[9] * dz) / s,
            (m[2] * dx + m[6] * dy + m[10] * dz) / s);
    }

    private static Vector3 SafeNormalize(Vector3 v)
    {
        var len = v.Length();
        return len > 1e-12f ? v / len : Vector3.Zero;
    }

    private static Vector4 FromTo(Vector3 a, Vector3 b)
    {
        var d = Vector3.Dot(a, b);
        if (d < -1f + 1e-6f)
        {
            var perp = SafeNormalize(MathF.Abs(a.X) < 0.9f ? new Vector3(0f, a.Z, -a.Y) : new Vector3(a.Z, 0f, -a.X));
            return new Vector4(perp.X, perp.Y, perp.Z, 0f);
        }
        var c = Vector3.Cross(a, b);
        var q = new Vector4(c.X, c.Y, c.Z, 1f + d);
        var len = q.Length();
        return len > 1e-12f ? q / len : new Vector4(0f, 0f, 0f, 1f);
    }

    private static Entity ReadEntity(ReadOnlySpan<uint> words, int at) =>
        new(words[at] | ((ulong)words[at + 1] << 32));

    private static void WriteVec3(Span<uint> words, int at, Vector3 v)
    {
        words[at] = FieldSchema.FloatToCanonicalBits(v.X);
        words[at + 1] = FieldSchema.FloatToCanonicalBits(v.Y);
        words[at + 2] = FieldSchema.FloatToCanonicalBits(v.Z);
    }

    private sealed record Segment(Entity Head, Entity Tail, List<Entity> Between);

    private static (List<Segment> Segments, (Entity Joint, Entity Target)? Invalid) CollectSegments(
        Entity root, Query joints, Query parents, ref RowLocation jLoc)
    {
        var segments = new List<Segment>();
        var visited = new HashSet<Entity>();
        var head = root;
        while (visited.Add(head))
        {
            if (!joints.Locate(head, ref jLoc) || jLoc.Chunk is null ||
                !jLoc.Chunk.TryGetColumn(VrmComponents.SpringJoint, out var jCol))
                return (segments, null);
            var tail = ReadEntity(jCol.Words, jLoc.Row * jCol.StrideWords + JointNextOff);
            var between = new List<Entity>();
            var node = JointPose.ParentOf(parents, tail);
            while (node != head)
            {
                if (!node.HasValue) return (segments, (head, tail));
                between.Add(node.Value);
                node = JointPose.ParentOf(parents, node.Value);
            }
            between.Reverse();
            segments.Add(new Segment(head, tail, between));
            head = tail;
        }
        return (segments, null);
    }

    public static SystemDefinition SpawnSpringsSystem { get; } = SystemDefinition.Define(
        "icicle.vrm.springBone.spawn",
        on: CoreSchedules.First,
        after: [SceneCodec.SpawnSceneInstancesSystemId, AnimationPlugin.EndInvalidPreviewSystemId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["roots"] = SystemParam.Query([QueryTerm.Read(VrmComponents.Model)]),
            ["targets"] = SystemParam.Query([QueryTerm.Read(AnimationComponents.AnimationTarget)]),
            ["joints"] = SystemParam.Query([QueryTerm.Read(VrmComponents.SpringJoint)]),
            ["chains"] = SystemParam.Query([QueryTerm.Read(VrmComponents.SpringChain)]),
            ["colliders"] = SystemParam.Query([QueryTerm.Read(VrmComponents.SpringCollider)]),
            ["hierarchy"] = SystemParam.Hierarchy(),
            ["assets"] = SystemParam.Res(AssetStore.Resource),
            ["commands"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var assets = ctx.Resource<AssetStore>("assets");
            var targets = ctx.Query("targets");
            var joints = ctx.Query("joints");
            var chains = ctx.Query("chains");
            var colliders = ctx.Query("colliders");
            var hier = ctx.Hierarchy;
            var cmds = ctx.Commands;

            ctx.Query("roots").ForEach((root, row) =>
            {
                var vh = row.GetField<uint>(VrmComponents.Model, "vrm");
                var sb = assets.GetData<VrmModelData>(vh)?.SpringBone;
                if (sb is null) return;

                var byId = IndexTargets(root, hier, targets);
                for (var ci = 0; ci < sb.Colliders.Count; ci++)
                {
                    var c = sb.Colliders[ci];
                    if (!c.Node.HasValue || !byId.TryGetValue(c.Node.Value, out var hostEntity)) continue;
                    if (hier.Children(hostEntity).Any(colliders.Has)) continue;
                    var matchingGroups = new List<int>();
                    for (var gi = 0; gi < sb.ColliderGroups.Count; gi++)
                    {
                        if (sb.ColliderGroups[gi].Contains(ci)) matchingGroups.Add(gi);
                    }
                    cmds.Spawn(
                        VrmComponents.SpringCollider.Init(
                            ("model", root),
                            ("groups", GroupBits(matchingGroups)),
                            ("shape", c.Shape),
                            ("offset", new[] { c.Offset.X, c.Offset.Y, c.Offset.Z }),
                            ("tail", new[] { c.Tail.X, c.Tail.Y, c.Tail.Z }),
                            ("radius", c.Radius)),
                        CoreComponents.Transform.Init(),
                        CoreComponents.ChildOf.Init(("parent", hostEntity)));
                }

                foreach (var s in sb.Springs)
                {
                    var nodeEntities = s.Joints.Select(j => j.Node.HasValue && byId.TryGetValue(j.Node.Value, out var e) ? (Entity?)e : null).ToArray();
                    for (var k = 0; k < s.Joints.Count - 1; k++)
                    {
                        var cur = nodeEntities[k];
                        var next = nodeEntities[k + 1];
                        if (!cur.HasValue || !next.HasValue || joints.Has(cur.Value)) continue;
                        var j = s.Joints[k];
                        cmds.Insert(cur.Value, VrmComponents.SpringJoint.Init(
                            ("next", next.Value),
                            ("stiffness", j.Stiffness),
                            ("gravityPower", j.GravityPower),
                            ("gravityDir", new[] { j.GravityDir.X, j.GravityDir.Y, j.GravityDir.Z }),
                            ("dragForce", j.DragForce),
                            ("hitRadius", j.HitRadius)));
                    }
                    if (nodeEntities.Length > 0 && nodeEntities[0] is { } first && !chains.Has(first))
                    {
                        var center = s.Center.HasValue && byId.TryGetValue(s.Center.Value, out var ce) ? (Entity?)ce : null;
                        if (center.HasValue)
                        {
                            cmds.Insert(first, VrmComponents.SpringChain.Init(
                                ("root", first),
                                ("model", root),
                                ("space", "center"),
                                ("center", center.Value),
                                ("colliderGroups", GroupBits(s.ColliderGroups))));
                        }
                        else
                        {
                            cmds.Insert(first, VrmComponents.SpringChain.Init(
                                ("root", first),
                                ("model", root),
                                ("colliderGroups", GroupBits(s.ColliderGroups))));
                        }
                    }
                }
            });
        });

    public static SystemDefinition LookAtSystem { get; } = SystemDefinition.Define(
        "icicle.vrm.lookAt",
        on: CoreSchedules.PostUpdate,
        @in: [TransformPlugin.PoseSetId],
        after: [AnimationPlugin.FabrikIkSystemId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["roots"] = SystemParam.Query([QueryTerm.Read(VrmComponents.Model), QueryTerm.Read(VrmComponents.LookAt), QueryTerm.Write(VrmComponents.Expressions)]),
            ["targets"] = SystemParam.Query([QueryTerm.Read(AnimationComponents.AnimationTarget)]),
            ["globals"] = SystemParam.Query([QueryTerm.Read(CoreComponents.GlobalTransform)]),
            ["nodes"] = SystemParam.Query([QueryTerm.Write(CoreComponents.Transform), QueryTerm.Write(CoreComponents.GlobalTransform)]),
            ["parents"] = SystemParam.Query([QueryTerm.Read(CoreComponents.ChildOf)]),
            ["hierarchy"] = SystemParam.Hierarchy(),
            ["assets"] = SystemParam.Res(AssetStore.Resource),
        },
        run: static ctx =>
        {
            var assets = ctx.Resource<AssetStore>("assets");
            var targets = ctx.Query("targets");
            var globals = ctx.Query("globals");
            var nodes = ctx.Query("nodes");
            var parents = ctx.Query("parents");
            var hier = ctx.Hierarchy;
            var world = hier as World;
            var scratch = t_exprScratch ??= new ExprScratch();
            var pose = new JointPose(nodes, globals, parents, hier);
            var tLoc = new RowLocation();

            ctx.Query("roots").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(VrmComponents.Model, out var modelCol) ||
                    !chunk.TryGetColumn(VrmComponents.LookAt, out var lookCol) ||
                    !chunk.TryGetColumn(VrmComponents.Expressions, out var exprCol))
                    return;

                var modelWords = modelCol.Words;
                var modelStride = modelCol.StrideWords;
                var lookWords = lookCol.Words;
                var lookFloats = lookCol.Floats;
                var lookStride = lookCol.StrideWords;
                var exprFloats = exprCol.Floats;
                var exprStride = exprCol.StrideWords;
                var entities = chunk.Entities;
                Span<float> headMat = stackalloc float[12];

                for (var row = from; row < to; row++)
                {
                    var vh = modelWords[row * modelStride + ModelVrmOff];
                    var data = assets.GetData<VrmModelData>(vh);
                    if (data is null) continue;
                    var lb = row * lookStride;
                    var mode = lookWords[lb + LookAtModeOff];
                    if (mode is not (LookAtModeEntity or LookAtModePoint)) continue;
                    if (mode == LookAtModeEntity && ReadEntity(lookWords, lb + LookAtTargetOff).IsNone)
                        throw new InvalidOperationException($"{LookAtName} on {entities[row]} is in \"entity\" mode but has no target Entity.");

                    var byId = scratch.TargetsById;
                    byId.Clear();
                    IndexTargetsInto(entities[row], hier, world, targets, ref tLoc, byId);
                    if (!data.Humanoid.TryGetValue("head", out var headId) || !byId.TryGetValue(headId, out var headEntity)) continue;
                    if (!JointPose.TryGetGlobal(globals, headEntity, headMat)) continue;
                    JointPose.RequireFinite(LookAtName, entities[row], "head GlobalTransform", headMat);

                    Vector3 point;
                    if (mode == LookAtModePoint)
                    {
                        var pb = lb + LookAtPointOff;
                        point = new Vector3(lookFloats[pb], lookFloats[pb + 1], lookFloats[pb + 2]);
                        JointPose.RequireFinite(LookAtName, entities[row], "point", point);
                    }
                    else
                    {
                        if (!JointPose.TryGetWorldPosition(globals, ReadEntity(lookWords, lb + LookAtTargetOff), out point))
                            continue;
                        JointPose.RequireFinite(LookAtName, entities[row], "target position", point);
                    }

                    var headRest = data.LookAtRest?.Head ?? new Vector4(0f, 0f, 0f, 1f);
                    var eyeFrame = TransformMath.GlobalMatrix(
                        new TransformData(data.LookAt.OffsetFromHeadBone, InverseUnitQuat(headRest), Vector3.One),
                        headMat);

                    double a = eyeFrame[0], b = eyeFrame[1], c = eyeFrame[2], tx = eyeFrame[3];
                    double d = eyeFrame[4], e = eyeFrame[5], f = eyeFrame[6], ty = eyeFrame[7];
                    double g = eyeFrame[8], h = eyeFrame[9], i = eyeFrame[10], tz = eyeFrame[11];
                    double dx = point.X - tx, dy = point.Y - ty, dz = point.Z - tz;
                    double ca = e * i - f * h, cb = f * g - d * i, cc = d * h - e * g;
                    var det = a * ca + b * cb + c * cc;
                    if (Math.Abs(det) < 1e-12) continue;

                    var lx = (ca * dx + (c * h - b * i) * dy + (b * f - c * e) * dz) / det;
                    var ly = (cb * dx + (a * i - c * g) * dy + (c * d - a * f) * dz) / det;
                    var lz = (cc * dx + (b * g - a * h) * dy + (a * e - b * d) * dz) / det;
                    var yaw = Math.Atan2(lx, lz) * 180.0 / Math.PI;
                    var pitch = Math.Atan2(-ly, Math.Sqrt(lx * lx + lz * lz)) * 180.0 / Math.PI;

                    if (data.LookAt.Type == "expression")
                    {
                        var wSpan = exprFloats.Slice(row * exprStride + ExprWeightsOff, VrmComponents.MaxExpressions);
                        wSpan[LookUpIndex] = pitch < 0 ? MapRange(pitch, data.LookAt.VerticalUp) : 0f;
                        wSpan[LookUpIndex + 1] = pitch > 0 ? MapRange(pitch, data.LookAt.VerticalDown) : 0f;
                        wSpan[LookUpIndex + 2] = yaw > 0 ? MapRange(yaw, data.LookAt.HorizontalOuter) : 0f;
                        wSpan[LookUpIndex + 3] = yaw < 0 ? MapRange(yaw, data.LookAt.HorizontalOuter) : 0f;
                    }
                    else
                    {
                        var pitchOut = pitch > 0
                            ? MapRange(pitch, data.LookAt.VerticalDown)
                            : -MapRange(pitch, data.LookAt.VerticalUp);

                        void AimEye(string bone, bool isLeft, VrmEyeRest? eyeRest)
                        {
                            if (!data.Humanoid.TryGetValue(bone, out var eyeId) || !byId.TryGetValue(eyeId, out var eyeEntity)) return;
                            var hRange = (isLeft ? yaw > 0 : yaw < 0) ? data.LookAt.HorizontalOuter : data.LookAt.HorizontalInner;
                            var yawOut = Math.Sign(yaw) * MapRange(yaw, hRange);
                            var delta = YawPitch(yawOut, pitchOut);
                            Vector4 rot;
                            if (eyeRest is not null)
                            {
                                var parentInv = InverseUnitQuat(eyeRest.Parent);
                                rot = TransformMath.MultiplyRotations(parentInv, TransformMath.MultiplyRotations(delta, TransformMath.MultiplyRotations(eyeRest.Parent, eyeRest.Local)));
                            }
                            else
                            {
                                rot = delta;
                            }
                            pose.Rotate(eyeEntity, rot);
                        }

                        AimEye("leftEye", isLeft: true, data.LookAtRest?.LeftEye);
                        AimEye("rightEye", isLeft: false, data.LookAtRest?.RightEye);
                    }
                }
            });
        });

    public static SystemDefinition PrepareSpringBoneSystem { get; } = SystemDefinition.Define(
        "icicle.vrm.springBone.prepare",
        on: CoreSchedules.PostUpdate,
        @in: [TransformPlugin.PoseSetId],
        after: ["icicle.vrm.lookAt"],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["colliders"] = SystemParam.Query([QueryTerm.Read(VrmComponents.SpringCollider), QueryTerm.Read(CoreComponents.GlobalTransform), QueryTerm.Write(VrmComponents.SpringColliderWorld)]),
            ["chains"] = SystemParam.Query([QueryTerm.Write(VrmComponents.SpringChain)]),
            ["joints"] = SystemParam.Query([QueryTerm.Read(VrmComponents.SpringJoint)]),
            ["parents"] = SystemParam.Query([QueryTerm.Read(CoreComponents.ChildOf)]),
            ["log"] = SystemParam.Log(),
        },
        run: static ctx =>
        {
            ctx.Query("colliders").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(VrmComponents.SpringCollider, out var colCol) ||
                    !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol) ||
                    !chunk.TryGetColumn(VrmComponents.SpringColliderWorld, out var worldCol))
                    return;

                var colWords = colCol.Words;
                var colFloats = colCol.Floats;
                var colStride = colCol.StrideWords;
                var gtFloats = gtCol.Floats;
                var gtStride = gtCol.StrideWords;
                var worldWords = worldCol.Words;
                var worldStride = worldCol.StrideWords;

                for (var row = from; row < to; row++)
                {
                    var m = gtFloats.Slice(row * gtStride + GtMatrixOff, 12);
                    var cb = row * colStride;
                    var ob = cb + ColliderOffsetOff;
                    var fromW = ApplyMatrix(m, new Vector3(colFloats[ob], colFloats[ob + 1], colFloats[ob + 2]));
                    Vector3 toW;
                    if (colWords[cb + ColliderShapeOff] == ColliderShapeCapsule)
                    {
                        var tb = cb + ColliderTailOff;
                        toW = ApplyMatrix(m, new Vector3(colFloats[tb], colFloats[tb + 1], colFloats[tb + 2]));
                    }
                    else
                    {
                        toW = fromW;
                    }
                    var scale = MathF.Sqrt(m[0] * m[0] + m[4] * m[4] + m[8] * m[8]);
                    var wb = row * worldStride;
                    WriteVec3(worldWords, wb + ColliderWorldFromOff, fromW);
                    WriteVec3(worldWords, wb + ColliderWorldToOff, toW);
                    worldWords[wb + ColliderWorldRadiusOff] = FieldSchema.FloatToCanonicalBits(colFloats[cb + ColliderRadiusOff] * scale);
                }
            });

            var chains = ctx.Query("chains");
            var joints = ctx.Query("joints");
            var parents = ctx.Query("parents");
            var owner = new Dictionary<Entity, Entity>();
            var found = new List<(Entity Chain, Entity Root, Entity? Joint, Entity? Target, uint Status)>();
            var jLoc = new RowLocation();
            var cLoc = new RowLocation();

            chains.ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(VrmComponents.SpringChain, out var cCol)) return;
                var cWords = cCol.Words;
                var cStride = cCol.StrideWords;
                var entities = chunk.Entities;

                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    var root = ReadEntity(cWords, row * cStride + ChainRootOff);
                    var (segments, invalid) = CollectSegments(root, joints, parents, ref jLoc);
                    Entity? dup = null;
                    foreach (var seg in segments)
                    {
                        if (owner.ContainsKey(seg.Head)) { dup = seg.Head; break; }
                    }
                    if (dup.HasValue)
                    {
                        found.Add((e, root, dup, null, ChainStatusDuplicate));
                    }
                    else
                    {
                        foreach (var seg in segments) owner[seg.Head] = e;
                        found.Add(invalid.HasValue
                            ? (e, root, invalid.Value.Joint, invalid.Value.Target, ChainStatusInvalid)
                            : (e, root, null, null, ChainStatusActive));
                    }
                }
            });

            for (var i = 0; i < found.Count; i++)
            {
                var f = found[i];
                if (f.Status == ChainStatusDuplicate) continue;
                var anc = JointPose.ParentOf(parents, f.Root);
                while (anc.HasValue)
                {
                    if (owner.TryGetValue(anc.Value, out var other) && other != f.Chain)
                    {
                        found[i] = f with { Joint = anc.Value, Status = ChainStatusNested };
                        break;
                    }
                    anc = JointPose.ParentOf(parents, anc.Value);
                }
            }

            foreach (var f in found)
            {
                if (!chains.Locate(f.Chain, ref cLoc) || cLoc.Chunk is null ||
                    !cLoc.Chunk.TryGetColumn(VrmComponents.SpringChain, out var cCol))
                    continue;
                var statusIdx = cLoc.Row * cCol.StrideWords + ChainStatusOff;
                var prevRaw = cCol.Words[statusIdx];
                var prev = prevRaw < (uint)ChainStatusNames.Length ? prevRaw : ChainStatusActive;
                if (prev == f.Status) continue;
                cCol.Words[statusIdx] = f.Status;
                if (f.Joint.HasValue)
                {
                    ctx.Logger.Warn($"Spring chain {f.Chain} marked {ChainStatusNames[f.Status]} at joint {f.Joint.Value}.");
                }
            }
        });

    private static void RequireFiniteTransform(Entity entity, in TransformData t) =>
        JointPose.RequireFinite(
            SpringBoneName, entity, "Transform",
            t.Translation.X, t.Translation.Y, t.Translation.Z,
            t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W,
            t.Scale.X, t.Scale.Y, t.Scale.Z);

    private sealed class JointWork
    {
        public required Entity Head;
        public float Stiffness;
        public float GravityPower;
        public Vector3 GravityDir;
        public float DragForce;
        public float HitRadius;
        public Vector3 Translation;
        public Vector3 Scale;
        public Vector3 Axis;
        public required List<TransformData> Intermediates;
        public Vector4 Rest;
        public Vector3? Tail;
        public Vector3? Prev;
        public Vector4 Rotation;
    }

    public static SystemDefinition SpringBoneSystem { get; } = SystemDefinition.Define(
        "icicle.vrm.springBone",
        on: CoreSchedules.PostUpdate,
        @in: [TransformPlugin.PoseSetId],
        after: ["icicle.vrm.springBone.prepare"],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["chains"] = SystemParam.ParallelQuery([QueryTerm.Read(VrmComponents.SpringChain)]),
            ["joints"] = SystemParam.Query([QueryTerm.Write(VrmComponents.SpringJoint)]),
            ["nodes"] = SystemParam.Query([QueryTerm.Write(CoreComponents.Transform), QueryTerm.Write(CoreComponents.GlobalTransform)]),
            ["globals"] = SystemParam.Query([QueryTerm.Read(CoreComponents.GlobalTransform)]),
            ["colliders"] = SystemParam.Query([QueryTerm.Read(VrmComponents.SpringCollider), QueryTerm.Read(VrmComponents.SpringColliderWorld)]),
            ["parents"] = SystemParam.Query([QueryTerm.Read(CoreComponents.ChildOf)]),
            ["hierarchy"] = SystemParam.Hierarchy(),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var dt = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[TimeDtOff]);
            var steps = (int)Math.Ceiling(dt * 60.0 - 1e-3);
            if (steps <= 0) return;
            var h = dt / steps;

            var byModel = new Dictionary<Entity, List<(uint Groups, Vector3 From, Vector3 To, float Radius)>>();
            ctx.Query("colliders").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(VrmComponents.SpringCollider, out var colCol) ||
                    !chunk.TryGetColumn(VrmComponents.SpringColliderWorld, out var worldCol))
                    return;

                var colWords = colCol.Words;
                var colStride = colCol.StrideWords;
                var worldFloats = worldCol.Floats;
                var worldStride = worldCol.StrideWords;
                var entities = chunk.Entities;

                for (var row = from; row < to; row++)
                {
                    var cb = row * colStride;
                    var model = ReadEntity(colWords, cb + ColliderModelOff);
                    var groups = colWords[cb + ColliderGroupsOff];
                    var wb = row * worldStride;
                    var fb = wb + ColliderWorldFromOff;
                    var tb = wb + ColliderWorldToOff;
                    var fromW = new Vector3(worldFloats[fb], worldFloats[fb + 1], worldFloats[fb + 2]);
                    var toW = new Vector3(worldFloats[tb], worldFloats[tb + 1], worldFloats[tb + 2]);
                    var rad = worldFloats[wb + ColliderWorldRadiusOff];
                    JointPose.RequireFinite(SpringBoneName, entities[row], "SpringColliderWorld.from", fromW);
                    JointPose.RequireFinite(SpringBoneName, entities[row], "SpringColliderWorld.to", toW);
                    JointPose.RequireFinite(SpringBoneName, entities[row], "SpringColliderWorld.radius", rad);
                    if (!byModel.TryGetValue(model, out var list))
                    {
                        list = [];
                        byModel[model] = list;
                    }
                    list.Add((groups, fromW, toW, rad));
                }
            });

            var joints = ctx.Query("joints");
            var nodes = ctx.Query("nodes");
            var globals = ctx.Query("globals");
            var parents = ctx.Query("parents");
            var hier = ctx.Hierarchy;
            var jLoc = new RowLocation();
            var hLoc = new RowLocation();
            var tLoc = new RowLocation();
            var mLoc = new RowLocation();
            var pose = new JointPose(nodes, globals, parents, hier);
            var shapes = new List<(Vector3 From, Vector3 To, float Radius)>();

            ctx.Query("chains").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(VrmComponents.SpringChain, out var cCol)) return;
                var cWords = cCol.Words;
                var cStride = cCol.StrideWords;
                var chainEntities = chunk.Entities;
                Span<float> centerMat = stackalloc float[12];
                Span<float> topMat = stackalloc float[12];

                for (var row = from; row < to; row++)
                {
                    var cb = row * cStride;
                    var status = cWords[cb + ChainStatusOff];
                    if (status is ChainStatusDuplicate or ChainStatusNested) continue;
                    var root = ReadEntity(cWords, cb + ChainRootOff);
                    var model = ReadEntity(cWords, cb + ChainModelOff);
                    var space = cWords[cb + ChainSpaceOff];
                    var centerEnt = ReadEntity(cWords, cb + ChainCenterOff);
                    var groupMask = cWords[cb + ChainGroupsOff];

                    shapes.Clear();
                    if (byModel.TryGetValue(model, out var ml))
                    {
                        for (var i = 0; i < ml.Count; i++)
                        {
                            var s = ml[i];
                            if ((s.Groups & groupMask) != 0u) shapes.Add((s.From, s.To, s.Radius));
                        }
                    }

                    var hasCenter = space == ChainSpaceCenter && JointPose.TryGetGlobal(globals, centerEnt, centerMat);
                    var hasTop = pose.TryGetParentGlobal(root, topMat);
                    if (hasCenter) JointPose.RequireFinite(SpringBoneName, chainEntities[row], "center GlobalTransform", centerMat);
                    if (hasTop) JointPose.RequireFinite(SpringBoneName, chainEntities[row], "root parent GlobalTransform", topMat);

                    var (segments, _) = CollectSegments(root, joints, parents, ref jLoc);
                    var work = new List<JointWork>(segments.Count);

                    foreach (var seg in segments)
                    {
                        if (!joints.Locate(seg.Head, ref jLoc) || jLoc.Chunk is null ||
                            !jLoc.Chunk.TryGetColumn(VrmComponents.SpringJoint, out var jCol) ||
                            !nodes.Locate(seg.Head, ref hLoc) || hLoc.Chunk is null ||
                            !hLoc.Chunk.TryGetColumn(CoreComponents.Transform, out var hTfCol) ||
                            !nodes.Locate(seg.Tail, ref tLoc) || tLoc.Chunk is null ||
                            !tLoc.Chunk.TryGetColumn(CoreComponents.Transform, out var tTfCol))
                            break;

                        var ttb = tLoc.Row * tTfCol.StrideWords + TxTransOff;
                        var tFloats = tTfCol.Floats;
                        var target = new Vector3(tFloats[ttb], tFloats[ttb + 1], tFloats[ttb + 2]);
                        JointPose.RequireFinite(SpringBoneName, seg.Tail, "Transform.translation", target);
                        var intermediates = new List<TransformData>(seg.Between.Count);
                        float[]? tailParent = null;
                        foreach (var mid in seg.Between)
                        {
                            if (!nodes.Locate(mid, ref mLoc) || mLoc.Chunk is null ||
                                !mLoc.Chunk.TryGetColumn(CoreComponents.Transform, out var mTfCol))
                                break;
                            var td = mTfCol.Get<TransformData>(mLoc.Row);
                            RequireFiniteTransform(mid, td);
                            intermediates.Add(td);
                            tailParent = TransformMath.GlobalMatrix(td, tailParent ?? ReadOnlySpan<float>.Empty);
                        }
                        if (intermediates.Count != seg.Between.Count) break;

                        var headTf = hTfCol.Get<TransformData>(hLoc.Row);
                        RequireFiniteTransform(seg.Head, headTf);
                        var jWords = jCol.Words;
                        var jFloats = jCol.Floats;
                        var jb = jLoc.Row * jCol.StrideWords;
                        var rb = jb + JointRestOff;
                        JointPose.RequireFinite(SpringBoneName, seg.Head, "rest", jFloats.Slice(rb, 4));
                        var r0 = jFloats[rb];
                        var r1 = jFloats[rb + 1];
                        var r2 = jFloats[rb + 2];
                        var r3 = jFloats[rb + 3];
                        var fresh = r0 == 0f && r1 == 0f && r2 == 0f && r3 == 0f;
                        var rest = fresh ? headTf.Rotation : new Vector4(r0, r1, r2, r3);

                        Vector3? tailState = null;
                        Vector3? prevState = null;
                        if (!fresh)
                        {
                            var jtb = jb + JointTailOff;
                            var tp = new Vector3(jFloats[jtb], jFloats[jtb + 1], jFloats[jtb + 2]);
                            JointPose.RequireFinite(SpringBoneName, seg.Head, "tail", tp);
                            tailState = hasCenter ? ApplyMatrix(centerMat, tp) : tp;
                            var jpb = jb + JointPrevTailOff;
                            var pp = new Vector3(jFloats[jpb], jFloats[jpb + 1], jFloats[jpb + 2]);
                            JointPose.RequireFinite(SpringBoneName, seg.Head, "prevTail", pp);
                            prevState = hasCenter ? ApplyMatrix(centerMat, pp) : pp;
                        }

                        var gb = jb + JointGravityDirOff;
                        var x = new JointWork
                        {
                            Head = seg.Head,
                            Stiffness = jFloats[jb + JointStiffnessOff],
                            GravityPower = jFloats[jb + JointGravityPowerOff],
                            GravityDir = new Vector3(
                                BitConverter.UInt32BitsToSingle(jWords[gb] ^ JointGravityDirMask[0]),
                                BitConverter.UInt32BitsToSingle(jWords[gb + 1] ^ JointGravityDirMask[1]),
                                BitConverter.UInt32BitsToSingle(jWords[gb + 2] ^ JointGravityDirMask[2])),
                            DragForce = jFloats[jb + JointDragForceOff],
                            HitRadius = jFloats[jb + JointHitRadiusOff],
                            Translation = headTf.Translation,
                            Scale = headTf.Scale,
                            Axis = tailParent is not null ? ApplyMatrix(tailParent, target) : target,
                            Intermediates = intermediates,
                            Rest = rest,
                            Tail = tailState,
                            Prev = prevState,
                            Rotation = rest,
                        };
                        JointPose.RequireFinite(SpringBoneName, seg.Head, "stiffness", x.Stiffness);
                        JointPose.RequireFinite(SpringBoneName, seg.Head, "gravityPower", x.GravityPower);
                        JointPose.RequireFinite(SpringBoneName, seg.Head, "gravityDir", x.GravityDir);
                        JointPose.RequireFinite(SpringBoneName, seg.Head, "dragForce", x.DragForce);
                        JointPose.RequireFinite(SpringBoneName, seg.Head, "hitRadius", x.HitRadius);
                        work.Add(x);
                    }

                    for (var s = 0; s < steps; s++)
                    {
                        ReadOnlySpan<float> above = hasTop ? topMat : ReadOnlySpan<float>.Empty;
                        foreach (var x in work)
                        {
                            var restMat = TransformMath.GlobalMatrix(new TransformData(x.Translation, x.Rest, x.Scale), above);
                            var headPos = new Vector3(restMat[3], restMat[7], restMat[11]);
                            var restTail = ApplyMatrix(restMat, x.Axis);
                            var boneLen = (restTail - headPos).Length();
                            var tail = x.Tail ?? restTail;
                            var prev = x.Prev ?? restTail;
                            var inertia = (tail - prev) * (1f - x.DragForce);
                            var stiff = SafeNormalize(restTail - headPos) * (x.Stiffness * h);
                            var fall = x.GravityDir * (x.GravityPower * h);

                            Vector3 OnBone(Vector3 p) => headPos + SafeNormalize(p - headPos) * boneLen;

                            var next = OnBone(tail + inertia + stiff + fall);
                            for (var si = 0; si < shapes.Count; si++)
                            {
                                var (sFrom, sTo, radius) = shapes[si];
                                var along = sTo - sFrom;
                                var denom = Vector3.Dot(along, along);
                                var k = denom > 1e-12f ? Math.Clamp(Vector3.Dot(next - sFrom, along) / denom, 0f, 1f) : 0f;
                                var outVec = next - (sFrom + along * k);
                                var gap = outVec.Length() - radius - x.HitRadius;
                                if (gap < 0f) next -= SafeNormalize(outVec) * gap;
                            }
                            next = OnBone(next);
                            x.Prev = tail;
                            x.Tail = next;
                            x.Rotation = TransformMath.MultiplyRotations(
                                x.Rest,
                                FromTo(SafeNormalize(x.Axis), SafeNormalize(ApplyInverseMatrix(restMat, next))));

                            var nextAbove = TransformMath.GlobalMatrix(new TransformData(x.Translation, x.Rotation, x.Scale), above);
                            foreach (var mid in x.Intermediates)
                                nextAbove = TransformMath.GlobalMatrix(mid, nextAbove);
                            above = nextAbove;
                        }
                    }

                    foreach (var x in work)
                    {
                        if (joints.Locate(x.Head, ref jLoc) && jLoc.Chunk is not null &&
                            jLoc.Chunk.TryGetColumn(VrmComponents.SpringJoint, out var jCol))
                        {
                            var jWords = jCol.Words;
                            var jb = jLoc.Row * jCol.StrideWords;
                            var rb = jb + JointRestOff;
                            jWords[rb] = FieldSchema.FloatToCanonicalBits(x.Rest.X);
                            jWords[rb + 1] = FieldSchema.FloatToCanonicalBits(x.Rest.Y);
                            jWords[rb + 2] = FieldSchema.FloatToCanonicalBits(x.Rest.Z);
                            jWords[rb + 3] = FieldSchema.FloatToCanonicalBits(x.Rest.W);
                            if (x.Tail.HasValue)
                            {
                                var t = hasCenter ? ApplyInverseMatrix(centerMat, x.Tail.Value) : x.Tail.Value;
                                WriteVec3(jWords, jb + JointTailOff, t);
                            }
                            if (x.Prev.HasValue)
                            {
                                var p = hasCenter ? ApplyInverseMatrix(centerMat, x.Prev.Value) : x.Prev.Value;
                                WriteVec3(jWords, jb + JointPrevTailOff, p);
                            }
                        }
                        pose.SetRotation(x.Head, x.Rotation);
                    }

                    if (work.Count > 0) pose.Place(root);
                }
            });
        });

    public static SystemDefinition ExpressionsSystem { get; } = SystemDefinition.Define(
        "icicle.vrm.expressions",
        on: CoreSchedules.PostUpdate,
        after: [TransformPlugin.PoseSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["roots"] = SystemParam.Query([QueryTerm.Read(VrmComponents.Model), QueryTerm.Read(VrmComponents.Expressions)]),
            ["targets"] = SystemParam.Query([QueryTerm.Read(AnimationComponents.AnimationTarget)]),
            ["morphs"] = SystemParam.Query([QueryTerm.Write(AnimationComponents.MorphWeights)]),
            ["hierarchy"] = SystemParam.Hierarchy(),
            ["assets"] = SystemParam.Res(AssetStore.Resource),
        },
        run: static ctx =>
        {
            var assets = ctx.Resource<AssetStore>("assets");
            var targets = ctx.Query("targets");
            var morphs = ctx.Query("morphs");
            var hier = ctx.Hierarchy;
            var world = hier as World;
            var scratch = t_exprScratch ??= new ExprScratch();
            var mLoc = new RowLocation();
            var tLoc = new RowLocation();

            ctx.Query("roots").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(VrmComponents.Model, out var modelCol) ||
                    !chunk.TryGetColumn(VrmComponents.Expressions, out var exprCol))
                    return;

                var modelWords = modelCol.Words;
                var modelStride = modelCol.StrideWords;
                var exprFloats = exprCol.Floats;
                var exprStride = exprCol.StrideWords;
                var entities = chunk.Entities;
                Span<float> evalBuf = stackalloc float[VrmComponents.MaxExpressions];

                for (var row = from; row < to; row++)
                {
                    var vh = modelWords[row * modelStride + ModelVrmOff];
                    var data = assets.GetData<VrmModelData>(vh);
                    if (data is null || data.Expressions.Count == 0) continue;

                    var inputWeights = exprFloats.Slice(row * exprStride + ExprWeightsOff, VrmComponents.MaxExpressions);
                    var exprCount = Math.Min(data.Expressions.Count, VrmComponents.MaxExpressions);
                    EvaluateExpressions(data, inputWeights, evalBuf[..exprCount]);

                    var byId = scratch.TargetsById;
                    byId.Clear();
                    IndexTargetsInto(entities[row], hier, world, targets, ref tLoc, byId);

                    // Pass 1: zero every bound morph target index so unbound morph weights stay untouched.
                    for (var i = 0; i < exprCount; i++)
                    {
                        var binds = data.Expressions[i].MorphTargetBinds;
                        for (var bi = 0; bi < binds.Count; bi++)
                        {
                            var b = binds[bi];
                            if (!byId.TryGetValue(b.Node, out var te)) continue;
                            if (!morphs.Locate(te, ref mLoc) || mLoc.Chunk is null) continue;
                            if (!mLoc.Chunk.TryGetColumn(AnimationComponents.MorphWeights, out var mwCol)) continue;
                            mwCol.Floats[mLoc.Row * mwCol.StrideWords + MorphWeightsOff + b.Index] = 0f;
                        }
                    }

                    // Pass 2: accumulate weighted expression contributions directly into MorphWeights float column.
                    for (var i = 0; i < exprCount; i++)
                    {
                        var ew = evalBuf[i];
                        if (ew == 0f) continue;
                        var binds = data.Expressions[i].MorphTargetBinds;
                        for (var bi = 0; bi < binds.Count; bi++)
                        {
                            var b = binds[bi];
                            if (!byId.TryGetValue(b.Node, out var te)) continue;
                            if (!morphs.Locate(te, ref mLoc) || mLoc.Chunk is null) continue;
                            if (!mLoc.Chunk.TryGetColumn(AnimationComponents.MorphWeights, out var mwCol)) continue;
                            mwCol.Floats[mLoc.Row * mwCol.StrideWords + MorphWeightsOff + b.Index] += b.Weight * ew;
                        }
                    }
                }
            });
        });

    /// <summary>What <c>vrm.expression_state</c> tells of <paramref name="root"/>, or null when it is no VRM root with a ready Asset.</summary>
    private static JsonObject? ExpressionState(App app, Entity root)
    {
        var world = app.World;
        if (world.Get(root, VrmComponents.Model) is not { } model ||
            app.Assets.GetData<VrmModelData>((uint)model["vrm"]!) is not { } data)
        {
            return null;
        }
        var edit = app.Mode == AppMode.Edit;
        var layer = edit && PosePreview.GetLive(world) is { } live && live.Entity == root ? live.Expressions : null;
        var input = new float[VrmComponents.MaxExpressions];
        if (layer is not null) input = layer.Weights;
        else if (!edit && world.Get(root, VrmComponents.Expressions) is { } set) input = AnimationCodec.ToFloatArray(set["weights"]!);
        var effective = EvaluateExpressions(data, input);
        var expressions = new JsonArray();
        for (var i = 0; i < data.Expressions.Count; i++)
        {
            var e = data.Expressions[i];
            expressions.Add((JsonNode)new JsonObject
            {
                ["name"] = e.Name,
                ["isBinary"] = e.IsBinary,
                ["overrideMouth"] = e.OverrideMouth,
                ["overrideBlink"] = e.OverrideBlink,
                ["overrideLookAt"] = e.OverrideLookAt,
                ["input"] = ValueCodec.ShortestF32(Math.Clamp(input[i], 0f, 1f)),
                ["effective"] = ValueCodec.ShortestF32(effective[i]),
            });
        }
        return new JsonObject
        {
            ["entity"] = ValueCodec.EncodeEntityId(root),
            ["vrm"] = app.Assets.GetInfo((uint)model["vrm"]!)!.Ref,
            ["preview"] = layer is not null,
            ["expressions"] = expressions,
        };
    }

    public static InspectionMethodDefinition PreviewExpressionsMethod { get; } = InspectionMethodDefinition.DefineSync(
        "vrm.preview_expressions",
        "In Edit Mode, sets the Expression layer of the pose preview on a VRM root that is a Scene Instance, from input weights by Expression name. Expressions left out weigh 0; no weights at all end the layer and keep the pose. Returns what vrm.expression_state tells.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["weights"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = new JsonObject { ["type"] = "number" } },
            },
            required: ["entity", "weights"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            PosePreview.RequireEditMode(ctx.App);
            var world = ctx.App.World;
            var e = ValueCodec.ResolveEntity(world, p["entity"], "entity");
            var model = world.Get(e, VrmComponents.Model)
                ?? throw IcicleError.InvalidParams("entity", $"names Entity {e}, which is not a VRM root");
            SceneCodec.RequireReadyInstance(world, e);
            var data = ctx.App.Assets.GetData<VrmModelData>((uint)model["vrm"]!)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, $"The VRM Asset of Entity {e} is not ready.", path: "entity");

            var weights = new float[VrmComponents.MaxExpressions];
            var names = data.Expressions.Select(static x => x.Name).ToList();
            var given = (JsonObject)p["weights"]!;
            foreach (var (name, value) in given)
            {
                var index = names.IndexOf(name);
                if (index < 0) throw IcicleError.InvalidParams($"weights.{name}", $"names no Expression of this VRM; it has {string.Join(", ", names)}");
                JsonSchemaValidator.TryGetDouble(value, out var weight);
                weights[index] = Math.Clamp((float)weight, 0f, 1f);
            }

            var pose = PosePreview.GetLiveFor(world, e)?.Pose;
            PosePreview.Repose(world, e, pose, given.Count == 0 ? null : new ExpressionPreviewLayer(
                weights,
                (world, write) =>
                {
                    world.Insert(e, VrmComponents.ExpressionPreview.Init(("weights", AnimationCodec.BoxArray(weights))));
                    var byId = PosePreview.IndexTargets(world, e);
                    foreach (var (nodeId, sumMap) in ComputeMorphBinds(data, weights))
                    {
                        if (!byId.TryGetValue(nodeId, out var te)) continue;
                        var mRec2 = world.Get(te, AnimationComponents.MorphWeights);
                        if (mRec2 is null) continue;
                        var mw = AnimationCodec.ToFloatArray(mRec2["weights"]!);
                        foreach (var (idx, val) in sumMap) mw[idx] = val;
                        write(te, AnimationComponents.MorphWeights, new Dictionary<string, object?> { ["weights"] = AnimationCodec.BoxArray(mw) });
                    }
                },
                world =>
                {
                    if (world.Alive(e)) world.Remove(e, VrmComponents.ExpressionPreview);
                }));
            return ExpressionState(ctx.App, e);
        });

    public static InspectionMethodDefinition ExpressionStateMethod { get; } = InspectionMethodDefinition.DefineSync(
        "vrm.expression_state",
        "Reads each Expression of a VRM root (null when entity is none): its input weight, from the Edit Mode preview or from icicle.vrm.Expressions in Play Mode, and its weight after isBinary and the overrides; with the cursor of an earlier read as since, only when they changed (subscribable via since).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["since"] = JsonSchemaValidator.StringSchema(),
            },
            required: ["entity"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) => PosePreview.StateSince(
            ValueCodec.FindEntity(ctx.App.World, p["entity"]) is { } root ? ExpressionState(ctx.App, root) : null, p["since"]));

    private static void IndexTargetsInto(
        Entity e,
        IHierarchy hierarchy,
        World? world,
        Query targets,
        ref RowLocation loc,
        Dictionary<uint, Entity> map)
    {
        if (targets.Locate(e, ref loc) && loc.Chunk is not null &&
            loc.Chunk.TryGetColumn(AnimationComponents.AnimationTarget, out var tCol))
        {
            map.TryAdd(tCol.Words[loc.Row * tCol.StrideWords + TargetIdOff], e);
        }
        if (world is not null && world.Alive(e))
        {
            for (var link = world.FirstChildLink(e.Index); link != 0; link = world.NextSiblingLink(link - 1))
            {
                var idx = link - 1;
                if (world.TryGetLocationByIndex(idx, out var gen, out _, out _, out _))
                    IndexTargetsInto(Entity.FromParts(idx, gen), hierarchy, world, targets, ref loc, map);
            }
        }
        else
        {
            foreach (var child in hierarchy.Children(e))
                IndexTargetsInto(child, hierarchy, world, targets, ref loc, map);
        }
    }

    private static Dictionary<uint, Entity> IndexTargets(Entity root, IHierarchy hierarchy, Query targets)
    {
        var map = new Dictionary<uint, Entity>();
        void Visit(Entity e)
        {
            var tRow = targets.Get(e);
            if (tRow is not null) map.TryAdd(tRow.GetField<uint>(AnimationComponents.AnimationTarget, "id"), e);
            foreach (var child in hierarchy.Children(e)) Visit(child);
        }
        Visit(root);
        return map;
    }

    private static Vector3 ReadVec3(JsonNode? node, Vector3 fallback)
    {
        if (node is not JsonArray arr || arr.Count < 3) return fallback;
        return new Vector3(
            JsonSchemaValidator.TryGetDouble(arr[0], out var x) ? (float)x : fallback.X,
            JsonSchemaValidator.TryGetDouble(arr[1], out var y) ? (float)y : fallback.Y,
            JsonSchemaValidator.TryGetDouble(arr[2], out var z) ? (float)z : fallback.Z);
    }

    private static bool TryReadVec4(JsonNode? node, out Vector4 result)
    {
        if (node is JsonArray arr && arr.Count == 4 &&
            JsonSchemaValidator.TryGetDouble(arr[0], out var x) &&
            JsonSchemaValidator.TryGetDouble(arr[1], out var y) &&
            JsonSchemaValidator.TryGetDouble(arr[2], out var z) &&
            JsonSchemaValidator.TryGetDouble(arr[3], out var w))
        {
            result = new Vector4((float)x, (float)y, (float)z, (float)w);
            return true;
        }
        result = default;
        return false;
    }

    private static float[] ReadFloatArray(JsonNode? node, float[] fallback)
    {
        if (node is not JsonArray arr || arr.Count != fallback.Length) return (float[])fallback.Clone();
        var res = new float[fallback.Length];
        for (var i = 0; i < fallback.Length; i++)
            res[i] = JsonSchemaValidator.TryGetDouble(arr[i], out var d) ? (float)d : fallback[i];
        return res;
    }

    public static PluginDefinition Instance { get; } = new(
        "icicle.vrm",
        requires: [TransformPlugin.Instance, AnimationPlugin.Instance],
        register:
        [
            VrmKind,
            VrmComponents.Expressions,
            VrmComponents.Model,
            VrmComponents.ExpressionPreview,
            VrmComponents.LookAt,
            VrmComponents.SpringJoint,
            VrmComponents.SpringChain,
            VrmComponents.SpringColliderWorld,
            VrmComponents.SpringCollider,
            SpawnSpringsSystem,
            LookAtSystem,
            PrepareSpringBoneSystem,
            SpringBoneSystem,
            ExpressionsSystem,
            PreviewExpressionsMethod,
            ExpressionStateMethod,
        ]);
}

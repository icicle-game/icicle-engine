using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Selection;

namespace Icicle.Editor.Hierarchy;

/// <summary>Finds the limbs of a figure by the names of its Joints, and gives each the capsule and the limits of a grown person of 70 kg.</summary>
internal static partial class RagdollBuild
{
    private const string Ragdoll = "icicle.Ragdoll";
    private const string Part = "icicle.RagdollPart";
    private const float Degree = MathF.PI / 180f;

    private enum Limb { Hips, Torso, Head, UpperArm, Forearm, Thigh, Shin }

    /// <summary>Kilograms, and how many degrees a limb turns from how it is when the figure stands with its arms down. Bending a hanging limb forward counts up.</summary>
    private static readonly Dictionary<Limb, (float Mass, float BendMin, float BendMax, float Side, float Twist)> Limits = new()
    {
        [Limb.Hips] = (10f, 0f, 0f, 0f, 0f),
        [Limb.Torso] = (25f, -20f, 30f, 20f, 20f),
        [Limb.Head] = (5.6f, -40f, 40f, 35f, 50f),
        [Limb.UpperArm] = (2f, -40f, 130f, 80f, 45f),
        [Limb.Forearm] = (1.6f, 0f, 140f, 0f, 10f),
        [Limb.Thigh] = (8f, -30f, 110f, 35f, 25f),
        [Limb.Shin] = (4.3f, -135f, 0f, 0f, 5f),
    };

    // The first of these that is in a name decides. Null is for a Joint that moves with the limb above it.
    private static readonly (string Word, Limb? Limb)[] Words =
    [
        ("twist", null), ("roll", null), ("hand", null), ("finger", null), ("thumb", null), ("wrist", null), ("foot", null), ("toe", null), ("ankle", null),
        ("neck", null), ("clavicle", null), ("shoulder", null), ("armature", null), ("hair", null), ("skirt", null),
        ("forearm", Limb.Forearm), ("lowerarm", Limb.Forearm), ("elbow", Limb.Forearm), ("upperarm", Limb.UpperArm), ("uparm", Limb.UpperArm),
        ("lowerleg", Limb.Shin), ("shin", Limb.Shin), ("calf", Limb.Shin), ("knee", Limb.Shin),
        ("upperleg", Limb.Thigh), ("upleg", Limb.Thigh), ("thigh", Limb.Thigh),
        ("hips", Limb.Hips), ("pelvis", Limb.Hips), ("head", Limb.Head),
        ("arm", Limb.UpperArm), ("leg", Limb.Thigh),
        ("spine", Limb.Torso), ("torso", Limb.Torso), ("chest", Limb.Torso), ("waist", Limb.Torso),
    ];

    /// <summary>A Joint of the figure, placed in the space of its Animation Player.</summary>
    private sealed class Joint
    {
        public required ulong Entity;
        public required string Name;
        public required Joint? Parent;
        public required Vector3 Position;
        public required Quaternion Rotation;
        public required float Scale;
        public List<Joint> Children { get; } = [];
        /// <summary>What draws it: itself, or Entities below it that are no Joints.</summary>
        public List<ulong> Meshes { get; } = [];
        /// <summary>The nearest one above that is a part.</summary>
        public Joint? Above;
        public Limb? Limb;
        /// <summary>-1 on the left of the figure, 1 on its right, 0 for one that does not say.</summary>
        public int Side;

        public IEnumerable<Joint> Below => Children.SelectMany(static c => c.Below.Prepend(c));

        /// <summary>A direction or distance of the figure in the space of the Joint.</summary>
        public Vector3 Local(Vector3 inFigure) => Vector3.Transform(inFigure, Quaternion.Conjugate(Rotation)) / Scale;
    }

    /// <summary>The <c>world.apply</c> operations that make the figure below <paramref name="player"/> a Ragdoll, also when it was one with other parts.</summary>
    public static async Task<JsonArray> OpsAsync(AppSession app, EntityIndex index, ulong player)
    {
        var joints = await JointsAsync(app, index, player);
        var parts = PartsOf(joints);
        var place = Matrix(await app.PlaceAsync(player));
        var right = RightOf(joints, parts);
        var figure = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-right.Z, right.X));

        var ops = new JsonArray();
        void Insert(ulong entity, string component, JsonObject value) => ops.Add((JsonNode)new JsonObject
        {
            ["op"] = "insert",
            ["entity"] = entity,
            ["components"] = new JsonObject { [component] = value },
        });
        foreach (var joint in joints)
        {
            if (joint.Limb is null && index.ComponentsOf(joint.Entity).Contains(Part))
                ops.Add((JsonNode)new JsonObject { ["op"] = "remove", ["entity"] = joint.Entity, ["components"] = new JsonArray(Part) });
        }
        if (!index.ComponentsOf(player).Contains(Ragdoll)) Insert(player, Ragdoll, []);

        // How each part is turned when the figure stands with its arms down, from which its angles count.
        var standing = new Dictionary<Joint, Quaternion>();
        foreach (var joint in parts)
        {
            var limb = joint.Limb!.Value;
            var (along, length) = LengthOf(joint, parts, right);
            // A skin does not say which of it is the head, but how high the figure reaches; a hat does not count in full.
            if (limb == Limb.Head && joint.Meshes.Count == 0 && await BoxAsync(app, [.. joints.SelectMany(static j => j.Meshes)]) is var (_, top))
                length = Math.Clamp((top.Y - Vector3.Transform(joint.Position, place).Y) / Vector3.TransformNormal(along, place).Length(), 0.7f * length, 1.8f * length);
            var stands = limb is Limb.UpperArm or Limb.Forearm ? TurnTo(along, -Vector3.UnitY) * joint.Rotation : joint.Rotation;
            standing[joint] = stands;
            var (near, far) = (0f, length);
            var radius = limb switch
            {
                Limb.Hips => 0.65f * length,
                Limb.Torso => Pair(parts, Limb.UpperArm) is var (one, two) ? 0.32f * Vector3.Distance(one.Position, two.Position) : 0.27f * length,
                Limb.Head => 0.5f * length,
                // Legs that stand next to each other must not touch.
                Limb.Thigh or Limb.Shin when Pair(parts, Limb.Thigh) is var (left, other) => MathF.Min(0.2f * length, 0.45f * Vector3.Distance(left.Position, other.Position)),
                _ => 0.2f * length,
            };
            if (limb == Limb.Hips) (near, far) = (-length, length);
            if (joint.Meshes.Count > 0 && await BoxAsync(app, joint.Meshes) is var (min, max))
            {
                var world = Vector3.Normalize(Vector3.TransformNormal(along, place));
                var side = Vector3.Normalize(Vector3.Cross(world, MathF.Abs(world.Z) < 0.7f ? Vector3.UnitZ : Vector3.UnitX));
                var scale = Vector3.TransformNormal(along, place).Length();
                float Reach(Vector3 direction) => Vector3.Dot(Vector3.Abs(direction), (max - min) * 0.5f) / scale;
                var (wide, deep) = (Reach(side), Reach(Vector3.Cross(world, side)));
                radius = limb is Limb.Hips or Limb.Torso or Limb.Head ? (wide + deep) * 0.5f : MathF.Min(wide, deep);
                var middle = Vector3.Dot(world, (min + max) * 0.5f - Vector3.Transform(joint.Position, place)) / scale;
                (near, far) = (middle - Reach(world), middle + Reach(world));
            }
            // The round ends are part of the length.
            var inset = MathF.Min(radius, (far - near) * 0.5f);
            var limits = Limits[limb];
            Insert(joint.Entity, Part, new JsonObject
            {
                ["from"] = Numbers(joint.Local(along * (near + inset))),
                ["to"] = Numbers(joint.Local(along * (far - inset))),
                ["radius"] = Number(radius / joint.Scale),
                ["mass"] = Number(limits.Mass),
                ["axis"] = Numbers(Vector3.Transform(right, Quaternion.Conjugate(stands))),
                ["bendMin"] = Number(limits.BendMin * Degree),
                ["bendMax"] = Number(limits.BendMax * Degree),
                ["side"] = Number(limits.Side * Degree),
                ["twist"] = Number(limits.Twist * Degree),
                ["rest"] = Numbers(Quaternion.Normalize(Quaternion.Conjugate(joint.Above is { } above ? standing[above] : figure) * stands)),
            });
        }
        return ops;
    }

    /// <summary>The Joints below the Animation Player, each after the one it hangs on. What another Animation Player moves is not part of the figure.</summary>
    private static async Task<List<Joint>> JointsAsync(AppSession app, EntityIndex index, ulong player)
    {
        var joints = new List<Joint>();
        // A figure whose Entities do not say what a clip or a skin moves has only Joints.
        bool Moves(ulong entity) => index.ComponentsOf(entity).Contains("icicle.AnimationTarget") || index.ComponentsOf(entity).Contains("icicle.Joint");
        bool AnyMoves(ulong entity) => index.ChildrenOf(entity).Any(child => Moves(child) || AnyMoves(child));
        var said = AnyMoves(player);
        async Task AddBelowAsync(ulong entity, Joint? parent)
        {
            foreach (var child in index.ChildrenOf(entity))
            {
                var components = index.ComponentsOf(child);
                if (!components.Contains("icicle.Transform") || components.Contains("icicle.AnimationPlayer") || components.Contains(Ragdoll)) continue;
                var draws = components.Contains("icicle.MeshRenderer");
                if (said && !Moves(child) && !AnyMoves(child))
                {
                    if (draws) parent?.Meshes.Add(child);
                    await AddBelowAsync(child, parent);
                    continue;
                }
                var read = await app.CallAsync("world.get_components", new JsonObject { ["entity"] = child, ["components"] = new JsonArray("icicle.Transform") });
                var transform = read!["components"]!["icicle.Transform"]!;
                float At(string field, int i) => (float)transform[field]![i]!.GetValue<double>();
                var (above, turned, scaled) = parent is null ? (Vector3.Zero, Quaternion.Identity, 1f) : (parent.Position, parent.Rotation, parent.Scale);
                var name = index.IdOf(child).Split('/')[^1];
                var joint = new Joint
                {
                    Entity = child,
                    Name = name,
                    Parent = parent,
                    Position = above + Vector3.Transform(new Vector3(At("translation", 0), At("translation", 1), At("translation", 2)) * scaled, turned),
                    Rotation = Quaternion.Normalize(turned * new Quaternion(At("rotation", 0), At("rotation", 1), At("rotation", 2), At("rotation", 3))),
                    Scale = scaled * At("scale", 0),
                    Side = SideOf(name),
                };
                if (draws) joint.Meshes.Add(child);
                parent?.Children.Add(joint);
                joints.Add(joint);
                await AddBelowAsync(child, joint);
            }
        }
        await AddBelowAsync(player, null);
        return joints;
    }

    private static List<Joint> PartsOf(List<Joint> joints)
    {
        var parts = new List<Joint>();
        foreach (var joint in joints)
        {
            joint.Above = joint.Parent is { Limb: null } parent ? parent.Above : joint.Parent;
            var limb = LimbOf(joint);
            // One Joint of a spine or of a limb with helpers is enough, and it is the first.
            if (limb is null || limb == joint.Above?.Limb || parts.Exists(p => p.Limb == limb && p.Side == joint.Side && (joint.Side != 0 || limb is Limb.Hips or Limb.Torso or Limb.Head))) continue;
            joint.Limb = limb;
            parts.Add(joint);
        }
        var loose = parts.FindAll(static p => p.Above is null);
        if (parts.Count < 2)
            throw new IcicleError(IcicleErrorCodes.NotFound, "The Joints below the Animation Player have none of the names of limbs: hips or pelvis, spine or torso, head, upper arm, forearm, thigh and shin.");
        if (loose.Count > 1)
            throw new IcicleError(IcicleErrorCodes.BadState, $"\"{loose[0].Name}\" and \"{loose[1].Name}\" hang on no other limb, but only one may: usually the hips, with the spine and both thighs below them.");
        return parts;
    }

    private static Limb? LimbOf(Joint joint)
    {
        var letters = string.Concat(joint.Name.Where(char.IsLetter)).ToLowerInvariant();
        foreach (var (word, limb) in Words)
        {
            if (!letters.Contains(word, StringComparison.Ordinal)) continue;
            // A plain "arm" or "leg" is the upper half, unless it hangs on one.
            return (word, joint.Above?.Limb) switch
            {
                ("arm", Limb.UpperArm) => Limb.Forearm,
                ("leg", Limb.Thigh) => Limb.Shin,
                _ => limb,
            };
        }
        return null;
    }

    [GeneratedRegex("[A-Z]?[a-z]+|[A-Z]+(?![a-z])")]
    private static partial Regex WordsOfName();

    private static int SideOf(string name)
    {
        foreach (var word in WordsOfName().Matches(name).Select(static m => m.Value.ToLowerInvariant()))
        {
            if (word is "left" or "l") return -1;
            if (word is "right" or "r") return 1;
        }
        return 0;
    }

    private static (Joint Left, Joint Right)? Pair(List<Joint> parts, Limb limb) =>
        parts.Find(p => p.Limb == limb && p.Side < 0) is { } left && parts.Find(p => p.Limb == limb && p.Side > 0) is { } right ? (left, right) : null;

    /// <summary>The way to the right of the figure, which tells where it looks: along its feet, or by the names of its sides. Without either it looks along -Z.</summary>
    private static Vector3 RightOf(List<Joint> joints, List<Joint> parts)
    {
        var across = Vector3.Zero;
        // Both together, for each points a little outward.
        foreach (var toe in joints)
        {
            if (ToeNames().IsMatch(toe.Name) && toe.Parent is { } foot) across += Vector3.Cross(toe.Position - foot.Position, Vector3.UnitY);
        }
        if (across.Length() < 1e-4f && (Pair(parts, Limb.Thigh) ?? Pair(parts, Limb.UpperArm)) is var (left, right)) across = right.Position - left.Position;
        across.Y = 0f;
        return across.Length() > 1e-4f ? Vector3.Normalize(across) : Vector3.UnitX;
    }

    [GeneratedRegex("toe|ball", RegexOptions.IgnoreCase)]
    private static partial Regex ToeNames();

    /// <summary>In the figure, the direction of a part from its Joint, and how far it reaches.</summary>
    private static (Vector3 Along, float Length) LengthOf(Joint joint, List<Joint> parts, Vector3 right)
    {
        Joint? Next(params ReadOnlySpan<string> words)
        {
            foreach (var word in words)
            {
                if (joint.Below.FirstOrDefault(j => j.Name.Contains(word, StringComparison.OrdinalIgnoreCase)) is { } found) return found;
            }
            return null;
        }
        Joint? Hung(Limb limb) => parts.Find(p => p.Limb == limb && p.Above == joint);
        (Vector3, float) To(Vector3 end)
        {
            var way = end - joint.Position;
            return way.Length() > 1e-3f ? (Vector3.Normalize(way), way.Length()) : (Vector3.UnitY, 0.1f);
        }

        switch (joint.Limb)
        {
            case Limb.Hips:
                // Across, from thigh to thigh, so that the figure does not lie on a tip.
                return Pair(parts, Limb.Thigh) is var (left, other) ? (right, Vector3.Distance(left.Position, other.Position)) : (right, 0.18f);
            case Limb.Torso:
                if ((Next("neck") ?? Hung(Limb.Head)) is { } top) return To(top.Position);
                return Pair(parts, Limb.UpperArm) is var (one, two) ? (Vector3.UnitY, MathF.Max(0.1f, (one.Position.Y + two.Position.Y) * 0.5f - joint.Position.Y)) : (Vector3.UnitY, 0.5f);
            case Limb.Head:
                return (Vector3.UnitY, Pair(parts, Limb.UpperArm) is var (a, b) ? 0.55f * Vector3.Distance(a.Position, b.Position) : 0.22f);
            case Limb.UpperArm when Hung(Limb.Forearm) is { } forearm:
                return To(forearm.Position);
            case Limb.Thigh when Hung(Limb.Shin) is { } shin:
                return To(shin.Position);
            case Limb.Forearm when Next("hand", "wrist") is { } hand:
                return To(hand.Position);
            case Limb.Shin when Next("foot", "ankle") is { } foot:
                return To(foot.Position);
            case Limb.Forearm or Limb.Shin when joint.Above is { Limb: Limb.UpperArm or Limb.Thigh } upper:
                // Nothing says where it ends: a lower half is about as long as the upper one, and goes on the same way.
                return To(joint.Position + (joint.Position - upper.Position));
            default:
                return (-Vector3.UnitY, 0.4f);
        }
    }

    private static Quaternion TurnTo(Vector3 from, Vector3 to)
    {
        var turn = new Quaternion(Vector3.Cross(from, to), 1f + Vector3.Dot(from, to));
        return turn.LengthSquared() > 1e-6f ? Quaternion.Normalize(turn) : Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
    }

    private static async Task<(Vector3 Min, Vector3 Max)?> BoxAsync(AppSession app, List<ulong> entities)
    {
        var box = await app.CallAsync("render.bounds", new JsonObject { ["entities"] = new JsonArray([.. entities]) });
        Vector3 Corner(string name) => new((float)box[name]![0]!.GetValue<double>(), (float)box[name]![1]!.GetValue<double>(), (float)box[name]![2]!.GetValue<double>());
        return box?["min"] is null ? null : (Corner("min"), Corner("max"));
    }

    /// <summary>Row vectors, as System.Numerics multiplies them, of a 3x4 matrix that holds its translation in the last column.</summary>
    private static Matrix4x4 Matrix(float[]? m) => m is null
        ? Matrix4x4.Identity
        : new Matrix4x4(m[0], m[4], m[8], 0f, m[1], m[5], m[9], 0f, m[2], m[6], m[10], 0f, m[3], m[7], m[11], 1f);

    // Ends up in a Scene file, where a tenth of a millimeter is enough.
    private static JsonNode Number(float value) => JsonValue.Create(Math.Round(value, 4) + 0.0);

    private static JsonArray Numbers(Vector3 v) => new(Number(v.X), Number(v.Y), Number(v.Z));

    private static JsonArray Numbers(Quaternion q)
    {
        if (q.W < 0f) q = -q;
        return new JsonArray(Math.Round(q.X, 6) + 0.0, Math.Round(q.Y, 6) + 0.0, Math.Round(q.Z, 6) + 0.0, Math.Round(q.W, 6) + 0.0);
    }
}

using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Importers;

/// <summary>Takes the travel out of the clips of a model, as the <c>rootMotion</c> table of its Import Settings says: the rest walks on the spot.</summary>
internal sealed class RootTrackExtractor
{
    // Between two keys a turn or a spline is no straight line, so the way is kept at least this often.
    private const float KeysPerSecond = 60f;

    // What a clip of a still figure may move by: meters, radians and parts of a scale.
    private const float Tolerance = 1e-4f;

    private readonly GltfDocument _doc;
    private readonly int _node;
    private readonly string _nodeId;
    private readonly HashSet<string>? _clips;
    private readonly bool _turn;
    private readonly bool _height;

    private RootTrackExtractor(GltfDocument doc, JsonFields settings, Dictionary<int, string> ids, IEnumerable<string> clips)
    {
        _doc = doc;
        _nodeId = settings.String("node");
        _node = ids.FirstOrDefault(id => id.Value == _nodeId, new KeyValuePair<int, string>(-1, "")).Key;
        if (_node < 0) throw IcicleError.UnknownName("node", _nodeId, ids.Values, "rootMotion.node");
        if (settings.StringsOrNull("clips") is { } listed)
        {
            _clips = [.. listed];
            var known = clips.ToHashSet(StringComparer.Ordinal);
            if (_clips.FirstOrDefault(name => !known.Contains(name)) is { } unknown) throw IcicleError.UnknownName("clip", unknown, known, "rootMotion.clips");
        }
        _turn = settings.BoolOrNull("turn") ?? true;
        _height = settings.BoolOrNull("height") ?? false;
    }

    public static JsonObject Schema => JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["node"] = JsonSchemaValidator.StringSchema(),
            ["clips"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema()),
            ["turn"] = JsonSchemaValidator.BoolSchema(),
            ["height"] = JsonSchemaValidator.BoolSchema(),
        },
        required: ["node"]);

    /// <summary>The extractor the settings ask for, or null.</summary>
    /// <param name="doc">The model.</param>
    /// <param name="settings">All Import Settings of it.</param>
    /// <param name="ids">The Scene Id of each node.</param>
    /// <param name="clips">Every clip of the model by its name.</param>
    public static RootTrackExtractor? Of(GltfDocument doc, JsonFields settings, Dictionary<int, string> ids, IEnumerable<string> clips) =>
        settings.ObjectOrNull("rootMotion") is { } wanted ? new RootTrackExtractor(doc, wanted, ids, clips) : null;

    /// <summary>Takes the travel of the node out of <paramref name="channels"/> and returns it; null for a clip that has none to take.</summary>
    public AnimationRootTrack? Take(string clip, List<AnimationChannelData> channels, Dictionary<int, uint> targets)
    {
        if (_clips?.Contains(clip) == false) return null;
        var move = Find(channels, targets[_node], "translation");
        var spin = Find(channels, targets[_node], "rotation");
        if (move < 0 && (spin < 0 || !_turn))
        {
            if (_clips is null) return null;
            throw new InvalidDataException($"The clip \"{clip}\" does not move \"{_nodeId}\", so it has no root motion to take.");
        }

        // From the parent of the node up to the root.
        var above = new List<(Vector3 Translation, Quaternion Rotation, Vector3 Scale)>();
        var aboveTurn = Quaternion.Identity;
        for (var at = _doc.Nodes[_node].Parent; at is { } parent; at = _doc.Nodes[parent].Parent)
        {
            var node = _doc.Nodes[parent];
            var place = Still(clip, channels, targets, parent, "translation", node.Translation.X, node.Translation.Y, node.Translation.Z);
            var turned = Still(clip, channels, targets, parent, "rotation", node.Rotation.X, node.Rotation.Y, node.Rotation.Z, node.Rotation.W);
            var scale = new Vector3(Still(clip, channels, targets, parent, "scale", node.Scale.X, node.Scale.Y, node.Scale.Z));
            var rotation = new Quaternion(turned[0], turned[1], turned[2], turned[3]);
            if (_turn && Vector3.Distance(scale, new Vector3(scale.X)) > 1e-3f * MathF.Abs(scale.X))
                throw new InvalidDataException($"\"{_nodeId}\" is below a node with a different scale on each axis, in which its turn cannot be taken; set rootMotion.turn = false.");
            if (scale.X * scale.Y * scale.Z == 0f) throw new InvalidDataException($"\"{_nodeId}\" is below a node of scale 0, so it has no root motion to take.");
            above.Add((new Vector3(place), rotation, scale));
            aboveTurn = rotation * aboveTurn;
        }
        var belowTurn = Quaternion.Inverse(aboveTurn);

        var rest = _doc.Nodes[_node];
        var times = KeyTimes([.. move < 0 ? [] : channels[move].Times, .. spin < 0 ? [] : channels[spin].Times]);
        var (moves, turns) = (new float[times.Length * 3], new float[times.Length]);
        var (stays, faces) = (new float[times.Length * 3], new float[times.Length * 4]);
        var nodeTurns = new Quaternion[times.Length];
        for (var i = 0; i < times.Length; i++)
        {
            var turn = spin < 0 ? rest.Rotation : new Vector4(Sample(channels[spin], times[i], 4)).AsQuaternion();
            nodeTurns[i] = Quaternion.Normalize(aboveTurn * turn);
        }
        var headings = _turn ? Headings(nodeTurns) : turns;
        var (firstPlace, isStill) = (Vector3.Zero, true);
        for (var i = 0; i < times.Length; i++)
        {
            var place = move < 0 ? rest.Translation : new Vector3(Sample(channels[move], times[i], 3));
            foreach (var node in above) place = Vector3.Transform(place * node.Scale, node.Rotation) + node.Translation;
            var (turn, turnedSoFar) = (nodeTurns[i], headings[i]);
            if (i == 0) firstPlace = place;
            var back = SimMath.AxisAngle(Vector3.UnitY, -turnedSoFar);
            // The node keeps its first place in the pose, seen from an Animation Player that goes and turns with it.
            var way = place - Vector3.Transform(firstPlace, Quaternion.Inverse(back));
            if (!_height) way.Y = 0f;
            isStill &= way.Length() <= Tolerance && MathF.Abs(turnedSoFar) <= Tolerance;
            way.CopyTo(moves, i * 3);
            turns[i] = turnedSoFar;
            var stay = Vector3.Transform(place - way, back);
            for (var k = above.Count - 1; k >= 0; k--) stay = Vector3.Transform(stay - above[k].Translation, Quaternion.Inverse(above[k].Rotation)) / above[k].Scale;
            stay.CopyTo(stays, i * 3);
            Quaternion.Normalize(belowTurn * back * turn).AsVector4().CopyTo(faces, i * 4);
        }
        if (isStill && _clips is null) return null;
        if (move >= 0) channels[move] = channels[move] with { Times = times, Values = stays, Interpolation = AnimationInterpolation.Linear };
        if (spin >= 0 && _turn) channels[spin] = channels[spin] with { Times = times, Values = faces, Interpolation = AnimationInterpolation.Linear };
        return new AnimationRootTrack(targets[_node], times, moves, turns, _height);
    }

    /// <summary>
    /// How far each turn has gone about the vertical since the first, past half a turn too. It is read from the direction
    /// across the node that stays nearest to level, because a direction that points up or down has no heading: a roll forward
    /// is read from the side of the node, a cartwheel from its front.
    /// </summary>
    private static float[] Headings(Quaternion[] turns)
    {
        var toFirst = Quaternion.Inverse(turns[0]);
        var (best, bestLevel) = (new float[turns.Length], -1f);
        for (var degrees = 0; degrees < 180; degrees++)
        {
            var angle = float.DegreesToRadians(degrees);
            var across = new Vector3(SimMath.Sin(angle), 0f, SimMath.Cos(angle));
            var (headings, level, heading) = (new float[turns.Length], 1f, 0f);
            for (var i = 0; i < turns.Length; i++)
            {
                var now = Vector3.Transform(across, turns[i] * toFirst);
                level = MathF.Min(level, new Vector2(now.X, now.Z).Length());
                heading += MathF.IEEERemainder(SimMath.Atan2(now.X, now.Z) - angle - heading, 2f * MathF.PI);
                headings[i] = heading;
            }
            if (level > bestLevel + Tolerance) (best, bestLevel) = (headings, level);
        }
        return best;
    }

    private static int Find(List<AnimationChannelData> channels, uint target, string path) => channels.FindIndex(c => c.Target == target && c.Path == path);

    /// <summary>What a node above holds during the whole clip: its rest value, or the value of a channel that never changes it.</summary>
    private float[] Still(string clip, List<AnimationChannelData> channels, Dictionary<int, uint> targets, int node, string path, params float[] rest)
    {
        var at = Find(channels, targets[node], path);
        if (at < 0) return rest;
        var first = Sample(channels[at], channels[at].Times[0], rest.Length);
        foreach (var time in KeyTimes(channels[at].Times))
        {
            var now = Sample(channels[at], time, rest.Length);
            for (var i = 0; i < now.Length; i++)
            {
                if (MathF.Abs(now[i] - first[i]) > Tolerance * MathF.Max(1f, MathF.Abs(first[i])))
                    throw new InvalidDataException($"The clip \"{clip}\" also moves a node above \"{_nodeId}\"; name that node in rootMotion.node, or keep it still.");
            }
        }
        return first;
    }

    private static float[] KeyTimes(float[] keys)
    {
        var times = new List<float>();
        foreach (var key in keys.Distinct().Order())
        {
            if (times.Count > 0)
            {
                var (from, parts) = (times[^1], (int)MathF.Ceiling((key - times[^1]) * KeysPerSecond - 0.01f));
                for (var i = 1; i < parts; i++) times.Add(from + (key - from) * i / parts);
            }
            times.Add(key);
        }
        return [.. times];
    }

    private static float[] Sample(AnimationChannelData channel, float time, int width)
    {
        var value = new float[width];
        AnimationCodec.SampleChannel(
            new AnimationChannel(channel.Target, channel.Path, channel.Interpolation, channel.Times, channel.Values, "", "", 0, width, channel.Path == "rotation", false),
            time,
            value);
        return value;
    }
}

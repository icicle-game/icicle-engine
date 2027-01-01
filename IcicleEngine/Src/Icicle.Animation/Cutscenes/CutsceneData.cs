using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Animation;

/// <summary>From when on the picture is that of <paramref name="View"/>.</summary>
/// <param name="View">An Entity with an <c>icicle.Shot</c>; null for the Camera of the game.</param>
/// <param name="Blend">Seconds to glide there from what was shown before; 0 cuts.</param>
/// <param name="Linear">Glides at an even speed, instead of starting and ending gently.</param>
public sealed record CutsceneShot(float At, string? View = null, float Blend = 0f, bool Linear = false);

/// <summary>An Animation Clip that a figure plays over whatever it does otherwise.</summary>
/// <param name="Who">Itself or something below it has the Animation Player.</param>
/// <param name="Clip">A reference to the Animation Clip.</param>
/// <param name="Length">Seconds; null for what is left of the clip, or of the cutscene when it loops.</param>
/// <param name="From">Second of the clip to begin at.</param>
/// <param name="FadeIn">Seconds to blend in from what the figure does otherwise.</param>
/// <param name="FadeOut">Seconds to blend back, before the end.</param>
/// <param name="Mark">An Entity at whose place the figure is, moved on by the travel of the clip; null leaves it where it is.</param>
public sealed record CutsceneClip(
    float At, string Who, string Clip, float? Length = null, float From = 0f, float Speed = 1f, bool Loop = false,
    float FadeIn = CutsceneClip.DefaultFade, float FadeOut = CutsceneClip.DefaultFade, string? Mark = null)
{
    public const float DefaultFade = 0.2f;
}

/// <summary>A sound, heard from <paramref name="Who"/> or the same everywhere.</summary>
/// <param name="Sound">A reference to the Audio.</param>
/// <param name="Length">Seconds; null for that of the sound, or for the rest of the cutscene when it loops.</param>
public sealed record CutsceneSound(
    float At, string Sound, string? Who = null, string Bus = CutsceneSound.DefaultBus, float Gain = 1f, float? Length = null, bool Loop = false,
    float FadeIn = 0f, float FadeOut = 0f)
{
    public const string DefaultBus = "sfx";
    public static IReadOnlyList<string> Buses { get; } = ["master", "music", "sfx", "voice", "ui"];
}

/// <summary>A line that somebody says, for the game to draw. <paramref name="Text"/> and <paramref name="Speaker"/> are what the game makes of them, such as keys of its <c>.locale</c>.</summary>
public sealed record CutsceneText(float At, float Length, string Text, string? Speaker = null);

/// <summary>Something that happens in the game, which is told of it by an <c>icicle.CutsceneEvent</c>.</summary>
public sealed record CutsceneEventData(float At, string Name, string Payload = "", float Value = 0f);

/// <summary>Keys on a field of a Component of <paramref name="Who"/>.</summary>
/// <param name="Path">The Property Path: <c>&lt;Component&gt;.&lt;field&gt;</c>.</param>
public sealed record CutsceneKeys(string Who, string Path, float[] Times, float[] Values, AnimationInterpolation Interpolation = AnimationInterpolation.Linear);

/// <summary>How much of a color lies over the picture: 0 none, 1 nothing but the color.</summary>
public sealed record CutsceneFade(float[] Times, float[] Values, Vector3 Color = default);

/// <summary>
/// What a <c>.cutscene</c> file says: shots, clips of figures, sounds, texts, events and keys, each from a second on. It is checked as
/// far as the file alone tells, here as in the Editor; the rest is checked when it is loaded and when it starts to play.
/// </summary>
public sealed record CutsceneData
{
    public const string KindId = "icicle.cutscene";
    public const string Format = "icicle.cutscene@1";
    /// <summary>As many as an <c>icicle.Cutscene</c> can give Entities for.</summary>
    public const int MaxCast = 8;
    /// <summary>How many clips one figure can play at the same time, for one to blend into the next.</summary>
    public const int ClipsAtOnce = 2;
    /// <summary>In UTF-8, for a longer one does not fit where the game reads it.</summary>
    public const int MaxTextBytes = 128;
    public const int MaxSpeakerBytes = 64;

    /// <summary>Seconds by which one block may begin before another is over: 0.6 and 1.8 do not add up to 2.4 as floats.</summary>
    private const float Rounding = 1e-4f;

    private static readonly TomlEmitSchema Layout = new(Table(
        ("format", Of("string")), ("duration", Of("number")), ("bars", Of("number")), ("cast", new JsonObject { ["type"] = "array", ["items"] = Of("string") }),
        ("shots", Tables(("at", Of("number")), ("view", Of("string")), ("blend", Of("number")), ("ease", Of("string")))),
        ("clips", Tables(
            ("at", Of("number")), ("who", Of("string")), ("clip", Of("string")), ("length", Of("number")), ("from", Of("number")), ("speed", Of("number")),
            ("loop", Of("boolean")), ("fadeIn", Of("number")), ("fadeOut", Of("number")), ("mark", Of("string")))),
        ("sounds", Tables(
            ("at", Of("number")), ("sound", Of("string")), ("who", Of("string")), ("bus", Of("string")), ("gain", Of("number")), ("length", Of("number")),
            ("loop", Of("boolean")), ("fadeIn", Of("number")), ("fadeOut", Of("number")))),
        ("texts", Tables(("at", Of("number")), ("length", Of("number")), ("speaker", Of("string")), ("text", Of("string")))),
        ("events", Tables(("at", Of("number")), ("name", Of("string")), ("payload", Of("string")), ("value", Of("number")))),
        ("keys", Tables(("who", Of("string")), ("path", Of("string")), ("interpolation", Of("string")), ("times", Numbers()), ("values", Numbers()))),
        ("fade", Table(("color", Numbers()), ("times", Numbers()), ("values", Numbers())))));

    public static AssetKindDefinition Kind { get; } = AuthoredAsset.Define<CutsceneData>(
        KindId, AssetSuffixes.Cutscene, new("Cutscene", "keyframe", "scene"), Parse, static cutscene => cutscene.ToJson(),
        resolve: static (cutscene, ctx) => cutscene.Plan = new CutscenePlan(cutscene, ctx), layout: Layout);

    /// <summary>Seconds.</summary>
    public required float Duration { get; init; }

    /// <summary>Width to height of the picture between the black bars; null for none.</summary>
    public float? Bars { get; init; }

    /// <summary>The names for which an <c>icicle.Cutscene</c> gives the Entities, in the order in which it does.</summary>
    public IReadOnlyList<string> Cast { get; init; } = [];
    public IReadOnlyList<CutsceneShot> Shots { get; init; } = [];
    public IReadOnlyList<CutsceneClip> Clips { get; init; } = [];
    public IReadOnlyList<CutsceneSound> Sounds { get; init; } = [];
    public IReadOnlyList<CutsceneText> Texts { get; init; } = [];
    public IReadOnlyList<CutsceneEventData> Events { get; init; } = [];
    public IReadOnlyList<CutsceneKeys> Keys { get; init; } = [];
    public CutsceneFade? Fade { get; init; }

    /// <summary>What is played, once it is loaded as an Asset.</summary>
    internal CutscenePlan? Plan { get; private set; }

    /// <summary>For how many seconds <paramref name="clip"/> is on, when its Animation Clip takes <paramref name="whole"/>.</summary>
    public float LengthOf(CutsceneClip clip, float whole) => MathF.Min(Duration - clip.At, clip.Length ?? (clip.Loop ? Duration : (whole - clip.From) / clip.Speed));

    /// <summary>For how many seconds <paramref name="sound"/> is on, when it takes <paramref name="whole"/> by itself.</summary>
    public float LengthOf(CutsceneSound sound, float whole) => MathF.Min(Duration - sound.At, MathF.Min(sound.Length ?? Duration, sound.Loop ? Duration : whole));

    /// <summary>Reads the document of a <c>.cutscene</c> file, without its Asset Id, and throws a <see cref="FormatException"/> for one that cannot be played.</summary>
    public static CutsceneData Parse(JsonObject doc)
    {
        var top = new Block(doc, "the cutscene", "format", "duration", "bars", "cast", "shots", "clips", "sounds", "texts", "events", "keys", "fade");
        if (top.Text("format") != Format) throw new FormatException($"format must be \"{Format}\"");
        var cutscene = new CutsceneData
        {
            Duration = top.Number("duration") ?? throw top.Fails("needs a duration"),
            Bars = top.Number("bars"),
            Cast = top.Texts("cast"),
            Shots = top.Blocks("shots", "shot", static b => new CutsceneShot(
                b.At(), b.Text("view"), b.Number("blend") ?? 0f, b.Text("ease") switch
                {
                    null or "smooth" => false,
                    "linear" => true,
                    var ease => throw b.Fails($"ease is smooth or linear, not \"{ease}\""),
                }), "at", "view", "blend", "ease"),
            Clips = top.Blocks("clips", "clip", static b => new CutsceneClip(
                b.At(), b.Needs("who"), b.Needs("clip"), b.Number("length"), b.Number("from") ?? 0f, b.Number("speed") ?? 1f, b.Is("loop"),
                b.Number("fadeIn") ?? CutsceneClip.DefaultFade, b.Number("fadeOut") ?? CutsceneClip.DefaultFade, b.Text("mark")),
                "at", "who", "clip", "length", "from", "speed", "loop", "fadeIn", "fadeOut", "mark"),
            Sounds = top.Blocks("sounds", "sound", static b => new CutsceneSound(
                b.At(), b.Needs("sound"), b.Text("who"), b.Text("bus") ?? CutsceneSound.DefaultBus, b.Number("gain") ?? 1f, b.Number("length"), b.Is("loop"),
                b.Number("fadeIn") ?? 0f, b.Number("fadeOut") ?? 0f),
                "at", "sound", "who", "bus", "gain", "length", "loop", "fadeIn", "fadeOut"),
            Texts = top.Blocks("texts", "text", static b => new CutsceneText(
                b.At(), b.Number("length") ?? throw b.Fails("needs a length"), b.Needs("text"), b.Text("speaker")), "at", "length", "text", "speaker"),
            Events = top.Blocks("events", "event", static b => new CutsceneEventData(
                b.At(), b.Needs("name"), b.Text("payload") ?? "", b.Number("value") ?? 0f), "at", "name", "payload", "value"),
            Keys = top.Blocks("keys", "keys", static b => new CutsceneKeys(
                b.Needs("who"), b.Needs("path"), b.Numbers("times"), b.Numbers("values"), b.Interpolation()), "who", "path", "interpolation", "times", "values"),
            Fade = doc["fade"] is null ? null : ReadFade(new Block(
                doc["fade"] as JsonObject ?? throw new FormatException("fade must be a table"), "fade", "color", "times", "values")),
        };
        cutscene.Check();
        return cutscene;
    }

    private static CutsceneFade ReadFade(Block b)
    {
        var color = b.Has("color") ? b.Numbers("color") : [0f, 0f, 0f];
        return color.Length == 3 ? new CutsceneFade(b.Numbers("times"), b.Numbers("values"), new Vector3(color)) : throw b.Fails("color is three numbers");
    }

    /// <summary>Throws a <see cref="FormatException"/> that names the block when this could not be played, whatever else there is.</summary>
    public void Check()
    {
        if (!(Duration > 0f) || !float.IsFinite(Duration)) throw new FormatException("duration must be above 0");
        if (Bars is { } bars && !(bars > 0f && float.IsFinite(bars))) throw new FormatException("bars must be above 0: the width of the picture between them to its height");
        if (Cast.Count > MaxCast) throw new FormatException($"cast has {Cast.Count} names, and at most {MaxCast} fit");
        if (Cast.Any(string.IsNullOrWhiteSpace)) throw new FormatException("a name in cast is empty");
        if (Cast.GroupBy(static name => name, StringComparer.Ordinal).FirstOrDefault(static g => g.Count() > 1) is { } twice)
            throw new FormatException($"cast has \"{twice.Key}\" twice");

        Each(Shots, "shot", static s => s.At, (shot, at, i) =>
        {
            NotNegative(shot.Blend, "blend", at);
            if (i > 0 && !(shot.At > Shots[i - 1].At)) throw new FormatException($"{at}: at must be after that of shot {i}");
            if (i > 0 && Shots[i - 1].At + Shots[i - 1].Blend > shot.At + Rounding) throw new FormatException($"shot {i}: its blend is not over when {at} begins");
            if (shot.At + shot.Blend > Duration + Rounding) throw new FormatException($"{at}: its blend is not over when the cutscene is");
        });
        Each(Clips, "clip", static c => c.At, (clip, at, i) =>
        {
            Kinds(clip.Clip, AnimationCodec.ClipKind.Id, "clip", at);
            CheckLength(clip.Length, at);
            NotNegative(clip.From, "from", at);
            if (!(clip.Speed > 0f) || !float.IsFinite(clip.Speed)) throw new FormatException($"{at}: speed must be above 0");
            NotNegative(clip.FadeIn, "fadeIn", at);
            NotNegative(clip.FadeOut, "fadeOut", at);
        });
        if (WhyTooManyClips([.. Clips.Select(clip => (clip, clip.Length ?? (clip.Loop ? Duration - clip.At : 0f)))]) is var (_, why)) throw new FormatException(why);
        Each(Sounds, "sound", static s => s.At, static (sound, at, _) =>
        {
            Kinds(sound.Sound, "icicle.audio", "sound", at);
            if (!CutsceneSound.Buses.Contains(sound.Bus, StringComparer.Ordinal)) throw new FormatException($"{at}: bus is one of {string.Join(", ", CutsceneSound.Buses)}, not \"{sound.Bus}\"");
            CheckLength(sound.Length, at);
            NotNegative(sound.Gain, "gain", at);
            NotNegative(sound.FadeIn, "fadeIn", at);
            NotNegative(sound.FadeOut, "fadeOut", at);
        });
        Each(Texts, "text", static t => t.At, (text, at, i) =>
        {
            CheckLength(text.Length, at);
            Fits(text.Text, MaxTextBytes, "text", at);
            Fits(text.Speaker, MaxSpeakerBytes, "speaker", at);
            for (var other = 0; other < Texts.Count; other++)
            {
                if (other != i && Texts[other].At <= text.At && text.At < Texts[other].At + Texts[other].Length - Rounding)
                    throw new FormatException($"{at}: text {other + 1} is not over yet, and one is shown at a time");
            }
        });
        Each(Events, "event", static e => e.At, static (e, at, _) =>
        {
            Fits(e.Name, AnimationCodec.MaxEventStringBytes, "name", at);
            Fits(e.Payload, AnimationCodec.MaxEventStringBytes, "payload", at);
            if (!float.IsFinite(e.Value)) throw new FormatException($"{at}: value must be a number");
        });
        Each(Keys, "keys", static _ => 0f, (keys, at, i) =>
        {
            CheckTimes(keys.Times, at);
            AnimationCodec.WidthOf(keys.Times, keys.Values, keys.Interpolation, at);
            if (keys.Values.Any(static v => !float.IsFinite(v))) throw new FormatException($"{at}: a value is not a number");
            for (var other = 0; other < i; other++)
            {
                if (Keys[other].Who == keys.Who && Keys[other].Path == keys.Path) throw new FormatException($"{at}: keys {other + 1} drive {keys.Path} of \"{keys.Who}\" too");
            }
        });
        if (Fade is { } fade)
        {
            CheckTimes(fade.Times, "fade");
            if (fade.Values.Length != fade.Times.Length) throw new FormatException("fade: needs one value for each time");
            if (fade.Values.Any(static v => !(v is >= 0f and <= 1f))) throw new FormatException("fade: a value is from 0 to 1");
            if (!(fade.Color is { X: >= 0f, Y: >= 0f, Z: >= 0f }) || !float.IsFinite(fade.Color.X + fade.Color.Y + fade.Color.Z)) throw new FormatException("fade: color is three numbers from 0 on");
        }
    }

    /// <summary>The place of a clip with which a figure has more at a time than it can play, or null. The length of one that the file does not give is that of the Asset, so it is known only later.</summary>
    internal static (int Clip, string Why)? WhyTooManyClips(IReadOnlyList<(CutsceneClip Clip, float Length)> clips)
    {
        for (var i = 0; i < clips.Count; i++)
        {
            var clip = clips[i].Clip;
            var others = clips.Where((other, o) => o != i && other.Clip.Who == clip.Who && (other.Clip.At < clip.At || (other.Clip.At == clip.At && o < i)) && clip.At < other.Clip.At + other.Length - Rounding);
            if (others.Count() >= ClipsAtOnce)
                return (i, $"clip {i + 1}: \"{clip.Who}\" plays {ClipsAtOnce} others already, and that is as many as go together");
        }
        return null;
    }

    private void Each<T>(IReadOnlyList<T> blocks, string name, Func<T, float> begins, Action<T, string, int> check)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            var at = $"{name} {i + 1}";
            if (!(begins(blocks[i]) is var second && second >= 0f && second <= Duration)) throw new FormatException($"{at}: at must be from 0 to {Text(Duration)}, the end");
            check(blocks[i], at, i);
        }
    }

    private static string Text(float value) => value.ToString(CultureInfo.InvariantCulture);

    private static void NotNegative(float value, string name, string at)
    {
        if (!(value >= 0f) || !float.IsFinite(value)) throw new FormatException($"{at}: {name} must not be negative");
    }

    private static void CheckLength(float? length, string at)
    {
        if (length is { } seconds && !(seconds > 0f && float.IsFinite(seconds))) throw new FormatException($"{at}: length must be above 0");
    }

    private static void Kinds(string reference, string kind, string name, string at)
    {
        if (AssetReference.TryParseParts(reference)?.Kind != kind) throw new FormatException($"{at}: {name} must be a reference to an {kind}, not \"{reference}\"");
    }

    private static void Fits(string? text, int bytes, string name, string at)
    {
        if (text is not null && Encoding.UTF8.GetByteCount(text) > bytes) throw new FormatException($"{at}: {name} is longer than {bytes} bytes");
    }

    private void CheckTimes(float[] times, string at)
    {
        if (times.Length == 0) throw new FormatException($"{at}: needs at least one time");
        AnimationCodec.CheckTimes(times, at);
        if (times[0] < 0f || times[^1] > Duration) throw new FormatException($"{at}: the times must be from 0 to {Text(Duration)}, the end");
    }

    public JsonObject ToJson()
    {
        static JsonNode N(float value) => ValueCodec.ShortestF32(value);
        static JsonArray List<T>(IReadOnlyList<T> blocks, Func<T, JsonObject> write) => [.. blocks.Select(block => (JsonNode)write(block))];
        static JsonObject With(JsonObject json, params ReadOnlySpan<(string Name, JsonNode? Value)> given)
        {
            foreach (var (name, value) in given)
            {
                if (value is not null) json[name] = value;
            }
            return json;
        }
        static JsonNode? Unless(float value, float usual) => value == usual ? null : N(value);
        static JsonNode? Maybe(float? value) => value is { } given ? N(given) : null;

        var doc = With(new JsonObject { ["format"] = Format, ["duration"] = N(Duration) }, ("bars", Maybe(Bars)));
        if (Cast.Count > 0) doc["cast"] = new JsonArray([.. Cast.Select(static name => (JsonNode)name)]);
        if (Shots.Count > 0)
            doc["shots"] = List(Shots, static s => With(new JsonObject { ["at"] = N(s.At) }, ("view", s.View), ("blend", Unless(s.Blend, 0f)), ("ease", s.Linear ? "linear" : null)));
        if (Clips.Count > 0)
        {
            doc["clips"] = List(Clips, static c => With(
                new JsonObject { ["at"] = N(c.At), ["who"] = c.Who, ["clip"] = c.Clip }, ("length", Maybe(c.Length)), ("from", Unless(c.From, 0f)),
                ("speed", Unless(c.Speed, 1f)), ("loop", c.Loop ? true : null), ("fadeIn", Unless(c.FadeIn, CutsceneClip.DefaultFade)),
                ("fadeOut", Unless(c.FadeOut, CutsceneClip.DefaultFade)), ("mark", c.Mark)));
        }
        if (Sounds.Count > 0)
        {
            doc["sounds"] = List(Sounds, static s => With(
                new JsonObject { ["at"] = N(s.At), ["sound"] = s.Sound }, ("who", s.Who), ("bus", s.Bus == CutsceneSound.DefaultBus ? null : s.Bus), ("gain", Unless(s.Gain, 1f)),
                ("length", Maybe(s.Length)), ("loop", s.Loop ? true : null), ("fadeIn", Unless(s.FadeIn, 0f)), ("fadeOut", Unless(s.FadeOut, 0f))));
        }
        if (Texts.Count > 0)
            doc["texts"] = List(Texts, static t => With(new JsonObject { ["at"] = N(t.At), ["length"] = N(t.Length), ["text"] = t.Text }, ("speaker", t.Speaker)));
        if (Events.Count > 0)
        {
            doc["events"] = List(Events, static e => With(
                new JsonObject { ["at"] = N(e.At), ["name"] = e.Name }, ("payload", e.Payload.Length > 0 ? e.Payload : null), ("value", Unless(e.Value, 0f))));
        }
        if (Keys.Count > 0)
        {
            doc["keys"] = List(Keys, static k => new JsonObject
            {
                ["who"] = k.Who,
                ["path"] = k.Path,
                ["interpolation"] = k.Interpolation.ToWireName(),
                ["times"] = AnimationCodec.Floats(k.Times),
                ["values"] = AnimationCodec.Floats(k.Values),
            });
        }
        if (Fade is { } fade)
        {
            doc["fade"] = With(
                new JsonObject { ["times"] = AnimationCodec.Floats(fade.Times), ["values"] = AnimationCodec.Floats(fade.Values) },
                ("color", fade.Color == default ? null : AnimationCodec.Floats([fade.Color.X, fade.Color.Y, fade.Color.Z])));
        }
        return doc;
    }

    private static JsonObject Of(string type) => new() { ["type"] = type };
    private static JsonObject Numbers() => new() { ["type"] = "array", ["items"] = Of("number") };
    private static JsonObject Tables(params (string Name, JsonObject Type)[] fields) => new() { ["type"] = "array", ["items"] = Table(fields) };

    private static JsonObject Table(params (string Name, JsonObject Type)[] fields) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(fields.Select(static f => KeyValuePair.Create(f.Name, (JsonNode?)f.Type))),
    };

    /// <summary>A table of the file, which says what is wrong with it by the name an author finds it under.</summary>
    private readonly struct Block
    {
        private readonly JsonObject _json;
        private readonly string _name;

        public Block(JsonObject json, string name, params string[] fields)
        {
            (_json, _name) = (json, name);
            foreach (var (field, _) in json)
            {
                if (!fields.Contains(field, StringComparer.Ordinal)) throw Fails($"\"{field}\" is not one of {string.Join(", ", fields)}");
            }
        }

        public FormatException Fails(string why) => new($"{_name}: {why}");

        public bool Has(string field) => _json[field] is not null;

        public string? Text(string field) => _json[field] is not { } node ? null
            : JsonSchemaValidator.TryGetString(node, out var text) && !string.IsNullOrWhiteSpace(text) ? text : throw Fails($"{field} must be a text that is not empty");

        public string Needs(string field) => Text(field) ?? throw Fails($"needs {field}");

        public float? Number(string field) => _json[field] is not { } node ? null : Finite(node, field);

        private float Finite(JsonNode? node, string field) =>
            JsonSchemaValidator.TryGetDouble(node, out var number) && float.IsFinite((float)number) ? (float)number : throw Fails($"{field} must be a number");

        public bool Is(string field) => _json[field] is { } node && (JsonSchemaValidator.TryGetBool(node, out var value) ? value : throw Fails($"{field} must be true or false"));

        public float At() => Number("at") ?? throw Fails("needs at, the second it begins");

        public float[] Numbers(string field)
        {
            var name = this;
            return _json[field] is JsonArray array ? [.. array.Select(node => name.Finite(node, field))] : throw Fails($"needs {field}, a list of numbers");
        }

        public string[] Texts(string field)
        {
            var block = this;
            return _json[field] switch
            {
                null => [],
                JsonArray array => [.. array.Select(node => JsonSchemaValidator.TryGetString(node, out var text) ? text : throw block.Fails($"{field} must be a list of texts"))],
                _ => throw Fails($"{field} must be a list of texts"),
            };
        }

        public AnimationInterpolation Interpolation()
        {
            try { return AnimationInterpolationExtensions.Parse(Text("interpolation")); }
            catch (FormatException ex) { throw Fails(ex.Message); }
        }

        public T[] Blocks<T>(string field, string name, Func<Block, T> read, params string[] fields) => _json[field] switch
        {
            null => [],
            JsonArray array => [.. array.Select((node, i) => read(new Block(
                node as JsonObject ?? throw new FormatException($"{field} must be a list of tables"), $"{name} {i + 1}", fields)))],
            _ => throw new FormatException($"{field} must be a list of tables"),
        };
    }
}

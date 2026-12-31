using Icicle.Animation;
using Icicle.Core;
using Icicle.Editor.Timeline;

namespace Icicle.Editor.Tests;

/// <summary>What the gestures and fields of the Editor make of a cutscene.</summary>
public sealed class CutsceneEditorTests
{
    private const string Look = "icicle.animationClip:anims/look.anim";
    private const string Bell = "icicle.audio:sounds/bell.wav";

    /// <summary>The clip takes 2 seconds and the sound 1.</summary>
    private static readonly Dictionary<string, float> Lengths = new() { [Look] = 2f, [Bell] = 1f };

    private static readonly CutsceneData Alarm = CutsceneData.Parse(TomlCodec.Parse($"""
        format = "icicle.cutscene@1"
        duration = 6.0

        [[shots]]
        at = 0.0
        view = "view_guard"

        [[shots]]
        at = 2.0
        view = "view_relic"

        [[shots]]
        at = 4.0
        blend = 1.0

        [[clips]]
        at = 0.0
        who = "guard"
        clip = "{Look}"

        [[clips]]
        at = 3.0
        who = "thief"
        clip = "{Look}"
        from = 0.5
        speed = 2.0

        [[clips]]
        at = 1.5
        who = "guard"
        clip = "{Look}"
        length = 1.0

        [[sounds]]
        at = 0.5
        sound = "{Bell}"

        [[sounds]]
        at = 1.0
        sound = "{Bell}"

        [[sounds]]
        at = 1.5
        sound = "{Bell}"
        length = 0.5

        [[texts]]
        at = 1.0
        length = 1.0
        text = "Who is there?"

        [[texts]]
        at = 3.0
        length = 1.0
        text = "Nobody."

        [[events]]
        at = 0.5
        name = "alarm"

        [[keys]]
        who = "guard"
        path = "icicle.Transform.translation"
        interpolation = "linear"
        times = [0.0, 1.0]
        values = [0.0, 0.0, 0.0, 2.0, 4.0, 6.0]

        [[keys]]
        who = "lamp"
        path = "icicle.PointLight.intensity"
        interpolation = "linear"
        times = [2.0, 3.0, 5.0]
        values = [10.0, 40.0, 10.0]

        [fade]
        times = [0.0, 0.5]
        values = [1.0, 0.0]
        """));

    private static float? LengthOf(string asset) => Lengths.TryGetValue(asset, out var seconds) ? seconds : null;

    private static bool Near(float a, float b) => MathF.Abs(a - b) < 1e-5f;

    private static void Same(IEnumerable<CutscenePart> expected, IEnumerable<CutscenePart> parts) => Assert.Equal(expected, parts);

    private static CutscenePart Shot(int index) => new(CutsceneList.Shots, index);
    private static CutscenePart Clip(int index) => new(CutsceneList.Clips, index);
    private static CutscenePart Text(int index) => new(CutsceneList.Texts, index);
    private static CutscenePart Key(int track, int key) => new(CutsceneList.Keys, track, key);

    [Fact]
    public void EachFigureHasARowAndSoundsThatOverlapGetAnother()
    {
        Assert.Equal(
            [
                "Shots  0,1,2", "Clips guard 0,2", "Keys guard translation 0", "Clips thief 1", "Keys lamp intensity 1",
                "Sounds  0,2", "Sounds  1", "Texts  0,1", "Events  0", "Fade  0",
            ],
            CutsceneEditor.Rows(Alarm, LengthOf).Select(static r => $"{r.List} {r.Who}{(r.Path is { } path ? " " + path[(path.LastIndexOf('.') + 1)..] : "")} {string.Join(",", r.Blocks)}"));

        // The camera is there from the beginning: it is where one starts.
        Assert.Equal(CutsceneList.Shots, Assert.Single(CutsceneEditor.Rows(new CutsceneData { Duration = 5f }, LengthOf)).List);
    }

    [Fact]
    public void ABlockReachesAsFarAsItIsOn()
    {
        (float, float) Span(CutscenePart part) => CutsceneEditor.SpanOf(Alarm, part, LengthOf);

        // A shot is on until the next one, and the last until the end.
        Assert.Equal((0f, 2f), Span(Shot(0)));
        Assert.Equal((4f, 6f), Span(Shot(2)));
        Assert.Equal((0f, 2f), Span(Clip(0)));
        // 1.5 seconds of the clip are left, at twice the speed.
        Assert.Equal((3f, 3.75f), Span(Clip(1)));
        Assert.Equal((1.5f, 2.5f), Span(Clip(2)));
        Assert.Equal((1.5f, 2f), Span(new(CutsceneList.Sounds, 2)));
        Assert.Equal((0.5f, 0.5f), Span(new(CutsceneList.Events, 0)));
        Assert.Equal((3f, 3f), Span(Key(1, 1)));
        Assert.Equal((0.5f, 0.5f), Span(new(CutsceneList.Fade, 0, 1)));

        // Until the Asset is read, a clip reaches to the end.
        Assert.Equal((3f, 6f), CutsceneEditor.SpanOf(Alarm, Clip(1), static _ => null));
    }

    [Fact]
    public void WhatIsMovedStaysOnFramesAndInTheCutscene()
    {
        var (moved, parts) = CutsceneEditor.Move(Alarm, [Clip(0), Text(0), Key(1, 2), new(CutsceneList.Events, 0)], 0.51)!.Value;
        Assert.Equal(0.5f, moved.Clips[0].At);
        Assert.Equal(1.5f, moved.Texts[0].At);
        Assert.Equal([2f, 3f, 5.5f], moved.Keys[1].Times);
        Assert.Equal(1f, moved.Events[0].At);
        Same([Clip(0), Text(0), new(CutsceneList.Events, 0), Key(1, 2)], parts);
        Assert.Same(Alarm.Sounds, moved.Sounds);

        // The first of them stops at the beginning, and the last at the end; they keep their distance.
        var back = CutsceneEditor.Move(Alarm, [Text(0), new(CutsceneList.Events, 0)], -3)!.Value.Next;
        Assert.Equal((0.5f, 0f), (back.Texts[0].At, back.Events[0].At));
        Assert.Equal(6f, CutsceneEditor.Move(Alarm, [Key(1, 2)], 9)!.Value.Next.Keys[1].Times[2]);
    }

    [Fact]
    public void AMovedShotTakesItsPlaceAmongTheOthers()
    {
        var (moved, parts) = CutsceneEditor.Move(Alarm, [Shot(0)], 3)!.Value;
        Assert.Equal(["view_relic", "view_guard", null], moved.Shots.Select(static s => s.View));
        Assert.Equal([2f, 3f, 4f], moved.Shots.Select(static s => s.At));
        Same([Shot(1)], parts);

        // Two at the same second cannot be told apart, nor can one begin while another still glides.
        Assert.Null(CutsceneEditor.Move(Alarm, [Shot(0)], 2));
        Assert.Null(CutsceneEditor.Move(Alarm, [Shot(0)], 4.5));
    }

    [Fact]
    public void AKeyThatIsMovedOnAnotherTakesItsPlace()
    {
        var (moved, parts) = CutsceneEditor.Move(Alarm, [Key(1, 0)], 1)!.Value;
        Assert.Equal([3f, 5f], moved.Keys[1].Times);
        Assert.Equal([10f, 10f], moved.Keys[1].Values);
        Same([Key(1, 0)], parts);
    }

    [Fact]
    public void AnEdgeThatIsDraggedLeavesTheOtherWhereItIs()
    {
        // The left edge of a clip shows less of its beginning, as much as its speed makes of it.
        var clip = CutsceneEditor.Trim(Alarm, Clip(1), atEnd: false, 3.2, LengthOf)!.Clips[1];
        Assert.Equal([3.2f, 0.9f, 0.55f], [clip.At, clip.From, clip.Length!.Value], Near);
        // It cannot begin before the Animation Clip does.
        var whole = CutsceneEditor.Trim(Alarm, Clip(1), atEnd: false, 0, LengthOf)!.Clips[1];
        Assert.Equal([2.75f, 0f, 1f], [whole.At, whole.From, whole.Length!.Value], Near);
        Assert.Equal(1f, CutsceneEditor.Trim(Alarm, Clip(0), atEnd: true, 1, LengthOf)!.Clips[0].Length);

        var text = CutsceneEditor.Trim(Alarm, Text(1), atEnd: false, 2.5, LengthOf)!.Texts[1];
        Assert.Equal((2.5f, 1.5f), (text.At, text.Length));
        // At least a frame of it is left.
        Assert.Equal(1f / 30f, CutsceneEditor.Trim(Alarm, Text(1), atEnd: true, 0, LengthOf)!.Texts[1].Length, 1e-5f);

        // The end of a shot is the beginning of the next.
        Assert.Equal([0f, 2.5f, 4f], CutsceneEditor.Trim(Alarm, Shot(0), atEnd: true, 2.5, LengthOf)!.Shots.Select(static s => s.At));
        Assert.Equal([0f, 2f, 3f], CutsceneEditor.Trim(Alarm, Shot(2), atEnd: false, 3, LengthOf)!.Shots.Select(static s => s.At));
        // The last one ends with the cutscene, which cannot be over before all of it began.
        Assert.Equal(7.5f, CutsceneEditor.Trim(Alarm, Shot(2), atEnd: true, 7.5, LengthOf)!.Duration);
        Assert.Null(CutsceneEditor.Trim(Alarm, Shot(2), atEnd: true, 4.5, LengthOf));
    }

    [Fact]
    public void WhatIsDeletedTakesItsRowAlongWhenItWasTheLast()
    {
        var left = CutsceneEditor.Delete(Alarm, [Shot(1), Clip(0), Clip(2), Key(0, 0), Key(1, 1), new(CutsceneList.Fade, 0, 0), new(CutsceneList.Fade, 0, 1)]);
        Assert.Equal([0f, 4f], left.Shots.Select(static s => s.At));
        Assert.Equal("thief", Assert.Single(left.Clips).Who);
        Assert.Equal([2f, 4f, 6f], left.Keys[0].Values);
        Assert.Equal([10f, 10f], left.Keys[1].Values);
        Assert.Null(left.Fade);
        Assert.Equal("lamp", Assert.Single(CutsceneEditor.Delete(Alarm, [Key(0, 0), Key(0, 1)]).Keys).Who);
    }

    [Fact]
    public void ACopyFollowsWhatItWasMadeOf()
    {
        var (next, parts) = CutsceneEditor.Duplicate(Alarm, [Clip(2), new(CutsceneList.Events, 0)], LengthOf);
        // From 0.5 to 2.5 are two seconds.
        Assert.Equal([0.5f, 2.5f], next.Events.Select(static e => e.At));
        Assert.Equal((4, 3.5f), (next.Clips.Count, next.Clips[3].At));
        Same([Clip(3), new(CutsceneList.Events, 1)], parts);

        // The cutscene grows when the copy needs it.
        var longer = CutsceneEditor.Duplicate(Alarm, [Shot(2)], LengthOf).Next;
        Assert.Equal((8f, 6f), (longer.Duration, longer.Shots[3].At));

        // A copy that has no room is refused, with the reason.
        Assert.Contains("shot 3", Assert.Throws<FormatException>(() => CutsceneEditor.Duplicate(Alarm, [Shot(0)], LengthOf)).Message);
    }

    [Fact]
    public void KeysAreAddedWithTheValueOfThatSecond()
    {
        var next = CutsceneEditor.AddKeys(Alarm, [Key(0, 0), Key(1, 0), new(CutsceneList.Fade, 0)], 0.2, static _ => false);
        Assert.Equal([0f, 0.4f, 0.8f, 1.2f, 2f, 4f, 6f], next.Keys[0].Values.Skip(2), Near);
        Assert.Equal([0.2f, 2f, 3f, 5f], next.Keys[1].Times);
        Assert.Equal(10f, next.Keys[1].Values[0]);
        Assert.Equal([1f, 0.6f, 0f], next.Fade!.Values, Near);
    }

    [Fact]
    public void AFieldOfAKeyIsAPlaceInTheDocument()
    {
        var json = CutsceneEditor.ToFields(Alarm);
        // Each key has its numbers together.
        Assert.Equal("[2,4,6]", json["keys"]![0]!["values"]![1]!.ToJsonString());
        Assert.Equal("40", json["keys"]![1]!["values"]![1]!.ToJsonString());
        json["keys"]![0]!["values"]![1] = new System.Text.Json.Nodes.JsonArray(7, 8, 9);
        json["texts"]![0]!["length"] = 0.5;
        // As a field that was emptied is.
        json["clips"]![2]!["length"] = null;

        var next = CutsceneEditor.FromFields(json);
        Assert.Equal([0f, 0f, 0f, 7f, 8f, 9f], next.Keys[0].Values);
        Assert.Equal(0.5f, next.Texts[0].Length);
        Assert.Null(next.Clips[2].Length);
        Assert.Throws<FormatException>(() => CutsceneEditor.FromFields(new() { ["format"] = CutsceneData.Format, ["duration"] = 0 }));
    }
}

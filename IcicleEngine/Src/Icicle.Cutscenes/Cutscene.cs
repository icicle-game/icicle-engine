using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Animation;
using Icicle.Core;

namespace Icicle.Cutscenes;

/// <summary>Whether a <see cref="Cutscene"/> is on.</summary>
public enum CutsceneState
{
    /// <summary>It shows nothing. Set it to give a cutscene up: what it only showed is gone, and what it changed so far stays.</summary>
    Stopped,
    /// <summary>It is on, and its time passes.</summary>
    Playing,
    /// <summary>It is on and stands still.</summary>
    Paused,
}

/// <summary>
/// Plays a Cutscene when it is sent <see cref="PlayCutscene"/>, or at once when its State is Playing. Only one that is not inside a Scene
/// Instance is kept in a save.
/// </summary>
[IcicleComponent("icicle.Cutscene", Icon = "keyframe", IconRank = 80)]
public partial struct Cutscene
{
    /// <summary>The Cutscene to play.</summary>
    [IcicleField(AssetKind = CutsceneData.KindId)]
    public AssetHandle Asset;
    /// <summary>Whether it is on. The engine sets Stopped at the end.</summary>
    public CutsceneState State;
    /// <summary>The second it is at, which the engine moves on. Write it to jump: events on the way are still sent, as skipped ones.</summary>
    [IcicleField(Min = 0, Unit = "s")]
    public float Time;
    /// <summary>The Camera that shows the shots, for whoever sees its picture; without one, the main Camera of every player. A Camera shows one Cutscene at a time.</summary>
    public Entity Camera;
    /// <summary>Who plays the parts that the Cutscene lists under <c>cast</c>, in that order. A part without an Entity is played by the one with that name as its Scene Id.</summary>
    public InlineArray8<Entity> Cast;
    /// <summary>The second up to which its events were sent, or -1 before it starts. The engine writes it, and a Scene keeps it.</summary>
    [IcicleField(Unit = "s")]
    public float Told = -1f;
}

/// <summary>Starts a <see cref="Cutscene"/> from its beginning, also one that is on.</summary>
[IcicleMessage("icicle.PlayCutscene")]
public partial struct PlayCutscene
{
    /// <summary>The Entity with the Cutscene.</summary>
    public Entity Cutscene;
}

/// <summary>Jumps to the end of a <see cref="Cutscene"/>: every event that has not come yet is sent, and keys and marks are as at its last second.</summary>
[IcicleMessage("icicle.SkipCutscene")]
public partial struct SkipCutscene
{
    /// <summary>The Entity with the Cutscene; without one, all that are on are skipped.</summary>
    public Entity Cutscene;
}

/// <summary>A <see cref="Cutscene"/> came to an event of its file. Each is sent once, also when it was skipped.</summary>
[IcicleMessage("icicle.CutsceneEvent")]
public partial struct CutsceneEvent
{
    /// <summary>The Entity with the Cutscene.</summary>
    public Entity Cutscene;
    /// <summary>Name of the event, as written in the file.</summary>
    public FixedString64 Name;
    /// <summary>Free text of the event; empty when it has none.</summary>
    public FixedString64 Payload;
    /// <summary>Number of the event; 0 when it has none.</summary>
    public float Value;
    /// <summary>Whether the player never saw that second. What the event changes has to happen all the same; what is only for show can be left out.</summary>
    public bool Skipped;
}

/// <summary>A <see cref="Cutscene"/> is over. One that is given up sends none.</summary>
[IcicleMessage("icicle.CutsceneFinished")]
public partial struct CutsceneFinished
{
    /// <summary>The Entity with the Cutscene.</summary>
    public Entity Cutscene;
    /// <summary>Whether it jumped to the end.</summary>
    public bool Skipped;
}

/// <summary>What the Cutscenes show now, for the Systems of the game that stand back for them and for the one that draws the text.</summary>
[IcicleResource("icicle.CutsceneNow", State = false, Local = false)]
public partial record struct CutsceneNow
{
    /// <summary>Whether a Cutscene is on, playing or paused.</summary>
    public bool Playing;
    /// <summary>The line that is said now, as written in the file: often a key of the game's <c>.locale</c>. Empty when nobody speaks.</summary>
    public FixedString128 Text;
    /// <summary>Who says it, as written in the file; empty when the file does not tell.</summary>
    public FixedString64 Speaker;
}

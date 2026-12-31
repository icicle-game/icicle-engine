# Icicle.Cutscenes

The types of `Icicle.Cutscenes` that a Game uses. Written by a test from the comments in the sources, do not edit.

- [CutsceneEvent](#cutsceneevent): A `CutsceneEvent.Cutscene` came to an event of its file.
- [CutsceneNow](#cutscenenow): What the Cutscenes show now, for the Systems of the game that stand back for them and for the one that draws the text.
- [PlayCutscene](#playcutscene): Starts a `PlayCutscene.Cutscene` from its beginning, also one that is on.
- [SkipCutscene](#skipcutscene): Jumps to the end of a `SkipCutscene.Cutscene`: every event that has not come yet is sent, and keys and marks are as at its last second.

## CutsceneEvent

`struct CutsceneEvent`

A `CutsceneEvent.Cutscene` came to an event of its file. Each is sent once, also when it was skipped.

Used in: NightWatch.

- `Entity Cutscene`: The Entity with the Cutscene.
- `FixedString64 Name`: Name of the event, as written in the file.
- `FixedString64 Payload`: Free text of the event; empty when it has none.
- `float Value`: Number of the event; 0 when it has none.
- `bool Skipped`: Whether the player never saw that second. What the event changes has to happen all the same; what is only for show can be left out.

## CutsceneNow

`record struct CutsceneNow : IEquatable<CutsceneNow>`

What the Cutscenes show now, for the Systems of the game that stand back for them and for the one that draws the text.

Used in: NightWatch.

- `bool Playing`: Whether a Cutscene is on, playing or paused.
- `FixedString128 Text`: The line that is said now, as written in the file: often a key of the game's `.locale`. Empty when nobody speaks.
- `FixedString64 Speaker`: Who says it, as written in the file; empty when the file does not tell.

## PlayCutscene

`struct PlayCutscene`

Starts a `PlayCutscene.Cutscene` from its beginning, also one that is on.

Used in: NightWatch.

- `Entity Cutscene`: The Entity with the Cutscene.

## SkipCutscene

`struct SkipCutscene`

Jumps to the end of a `SkipCutscene.Cutscene`: every event that has not come yet is sent, and keys and marks are as at its last second.

Used in: NightWatch.

- `Entity Cutscene`: The Entity with the Cutscene; without one, all that are on are skipped.

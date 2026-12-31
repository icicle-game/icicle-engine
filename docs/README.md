# Icicle Engine documentation

**English** | [简体中文](README.zh-CN.md)

The guides and concepts are written in Chinese for now. The tutorial and the reference are in English.

## Make your first game

[Star Catch](tutorial/star-catch.md): eight steps from an empty Project to a program that you can send to a friend.

## Do something

| Guide | |
| --- | --- |
| [State Trees](guides/state-trees.md) | Decide what a character does next |
| [Root Motion](guides/root-motion.md) | Let a clip carry its character along |
| [Ragdolls](guides/ragdolls.md) | Let a figure fall limp and get up again |
| [Cutscenes](guides/cutscenes.md) | Shots, acting, sounds, text and events on one timeline |
| [Baked lighting](guides/baked-lighting.md) | Work out the light that does not move ahead of time |
| [Sound](guides/sound.md) | Where a sound comes from, rooms with an echo, walls, headphones |
| [Terrain and plants](guides/terrain-and-plants.md) | Raise hills, sow grass and trees, and let the wind blow |
| [Water](guides/water.md) | Seas, lakes and ponds in which things float and characters swim |
| [Several players](guides/several-players.md) | One game over a network: rooms, the relay, answering each player at once, and what makes players differ |
| [Building blocks](guides/building-blocks.md) | Tile maps, sprite frames, a camera that follows, languages |
| [Dev Console](guides/dev-console.md) | Change settings of the running game |
| [Rewind](guides/rewind.md) | Go back to a past Step in the Editor, and play on from there |
| [Record and check](guides/record-and-check.md) | Record a play session, play back what failed for a player, write a check |
| [Publishing](guides/publish.md) | Desktop and Web, patches, ECS threads |
| [Android and iOS](guides/mobile.md) | Export and build the native projects |

The [Examples](examples.md) are complete Projects to read and to change.

## Look something up

Written by a program from the engine itself, so it matches the version you have.

| | |
| --- | --- |
| [Components](reference/components.md) | Every field with its default, range and unit |
| [Resources and Messages](reference/resources-and-messages.md) | What a System can ask for |
| [Systems](reference/systems.md) | The order of a Step, and who reads and writes what |
| [Plugins and options](reference/settings.md) | What `project.icicle` can turn on |
| [Types](reference/api) | The C# types, by module |
| [Commands](reference/cli.md) | `icicle` and its flags |
| [Console variables](reference/console.md) | What the Dev Console changes |
| [Protocol methods](reference/methods.md) | What a script or an agent can call |

## Understand the engine

[How the parts fit together](concepts/ecs.md), [optional Plugins](concepts/plugins.md), [what the engine promises at run time](concepts/runtime.md).

To work on the engine itself: [conventions](conventions.md), [no code for older versions](no-older-versions.md), the [glossary](../GLOSSARY.md), and the [decisions](adr) with their reasons.

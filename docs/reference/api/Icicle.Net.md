# Icicle.Net

The types of `Icicle.Net` that a Game uses. Written by a test from the comments in the sources, do not edit.

- [IcicleInputAttribute](#icicleinputattribute): Makes a `partial struct` what one player does in a tick, the only thing that travels to the others: at most 32 bytes.
- [NetSession](#netsession): The game with other players over a network, as a parameter of a System.
- [NetState](#netstate): How this machine stands to the other players.
- [PlayerInput](#playerinput): The one place where a game for several goes by the keys, the mouse, the window or the picture of this machine: it makes an input of them, and every System reads that from `Players`.
- [PlayerNumbers](#playernumbers): Numbers of players, from 1 up.
- [Players\<T>](#playerst): What every player does in this tick, as a parameter of a System: the same on every machine.

## IcicleInputAttribute

`class IcicleInputAttribute : Attribute`

Makes a `partial struct` what one player does in a tick, the only thing that travels to the others: at most 32 bytes. It says what is held and where one looks, never what happened: the last one is repeated for a player whose next comes late, and nobody may jump twice for that. The bounds of its fields hold for whatever comes from the others.

Used in: LakeLights.

- `IcicleInputAttribute(string id)`: Makes a `partial struct` what one player does in a tick, the only thing that travels to the others: at most 32 bytes. It says what is held and where one looks, never what happened: the last one is repeated for a player whose next comes late, and nobody may jump twice for that. The bounds of its fields hold for whatever comes from the others.
- `string Id`

## NetSession

`class NetSession : IResource<NetSession>, IStepSource`

The game with other players over a network, as a parameter of a System. Every machine plays the whole game, and only what the players do travels: a tick is a Step of 1/60 of a second, which all make with the same input. Played alone it is the same game with one player.

Used in: LakeLights.

- `static ResourceDefinition<NetSession> Definition`
- `NetState State`: Whether this machine plays alone or with others.
- `string? Room`: The name of the room, null when the game is played alone.
- `NetProblem Problem`: Why there is no game with others, or none any more. It stays until the next try.
- `string? ProblemText`: The same as a sentence in English, null while there is no problem.
- `int Delay`: How many ticks later what a player does counts, so that it is with all by then. It follows the connection.
- `int Behind`: How many ticks are sealed that this machine has not played.
- `int Ahead`: How many ticks this machine has played that are not sealed: what the others do in them is guessed.
- `int Corrections`: How often the others did something else than was guessed, so that this machine went back and played on from there.
- `void Create(string address, string room, int players, ReadOnlyMemory<byte> data = default(ReadOnlyMemory<byte>))`: Makes a room and begins the game anew in it, from its start Scene. Nothing waits for that: `NetSession.State` and `NetSession.Problem` tell how it went. Others come with `NetSession.Join` at any time; a game that is to begin with all of them waits in its own Systems until they are here.
- `void Join(string address, string room)`: Joins a room that somebody has made, as `NetSession.Create` does.
- `void Leave()`: Leaves the room and begins the game anew, alone.

## NetState

`enum NetState`

How this machine stands to the other players.

Used in: LakeLights.

- `Alone`: The game is played by one, and nobody else can be in it.
- `Connecting`: The relay was asked for a room. The game goes on until it begins anew in the room.
- `Joining`: The game catches up with what the others have done; its player is not in it yet.
- `Playing`: The player is in the game with the others.
- `Returning`: The connection is gone and tried again. The game stands still meanwhile, and only its Systems of `Extract` run, which can say so.

## PlayerInput

`static class PlayerInput`

The one place where a game for several goes by the keys, the mouse, the window or the picture of this machine: it makes an input of them, and every System reads that from `Players`.

Used in: LakeLights.

- `IRegistrable Define<TInput, T1>(string id, ReadInput<TInput, T1> read)` and 3 more: Runs `read` in each tick, before every System that reads `Players`. A key that was only tapped counts as held in it. Its parameters are those of a System. A game registers one.

## PlayerNumbers

`struct PlayerNumbers`

Numbers of players, from 1 up.

Used in: LakeLights.

- `int Count`: How many there are.
- `bool Contains(uint player)`: Whether the player with this number is among them.
- `Enumerator GetEnumerator()`

## Players\<T>

`struct Players<T> : ISystemParam<Players<T>>`

What every player does in this tick, as a parameter of a System: the same on every machine. Played alone it holds the one player there is.

Used in: LakeLights.

- `T this[uint player]`: What the player does now. One who is not here, and player 0, does nothing.
- `T Before(uint player)`: What the player did in the tick before: what is held now and was not then has just been pressed.
- `PlayerNumbers Here`: Who is here.
- `PlayerNumbers Joined`: Who has come in this tick, for the first time or again.
- `static Players<T> In(World world)`

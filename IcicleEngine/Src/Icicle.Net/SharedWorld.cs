using Icicle.Core;

namespace Icicle.Net;

/// <summary>
/// Finds the Systems of a game that would make the Worlds of its players come apart, because they write the World by something that is
/// another on each machine. It sees what a System asks for; it does not see a static field, the time of the day, or what one does with
/// the whole World.
/// </summary>
internal static class SharedWorld
{
    /// <summary>Object Resources that are no state and still the same at every player: they follow from the Steps alone.</summary>
    private static readonly HashSet<string> SameForAll = new(StringComparer.Ordinal)
    {
        "icicle.Assets", "icicle.StartData", "icicle.GameClock", "icicle.WorldStreamingRuntime", "icicle.VolumeOverlapState", "icicle.StateTrees",
        "icicle.FixedAnimation", "icicle.Cutscenes", "icicle.NavMesh", "icicle.PhysicsBackend", "icicle.PhysicsWorld", "icicle.PhysicsQueries", "icicle.physics.SyncState",
        "icicle.ragdoll.figures", "icicle.jolt.World", "icicle.water.surface",
    };

    /// <summary>Messages that are only heard here.</summary>
    private static readonly HashSet<string> OnlyHeard = new(StringComparer.Ordinal) { "icicle.PlaySound" };

    /// <summary>Systems of the engine outside of drawing that go by this machine: its keys, its screen and its loudspeaker.</summary>
    private static readonly string[] OfThisMachine =
    [
        "icicle.views.stepStart", "icicle.input.drain", "icicle.console.input", "icicle.audio.syncClock", "icicle.audio.hear", "icicle.ui.input", "icicle.input.step", "icicle.storage.report", "icicle.vrm.materials.show",
    ];

    /// <summary>
    /// The Systems that run once for each tick, however often the game goes back over it: they go by something that only this machine
    /// has and write nothing that the others have too. One that only saves is none: a save goes out when the tick is certain.
    /// </summary>
    public static HashSet<string> LocalSystemsOf(IRegistry registry) =>
    [
        .. OfThisMachine,
        .. OfTheGame(registry).Where(static system => system.Written is null && system.Entry.Value.Params.Values.Any(static param => param.Resource is { } resource && resource != StoragePlugin.Resource && IsOfThisMachine(resource)))
            .Select(static system => system.Entry.Id),
    ];

    // An object of the game that goes back with it is part of what is played, as its author has said.
    internal static bool IsOfThisMachine(ResourceDefinition resource) =>
        !resource.IsState && !SameForAll.Contains(resource.Id) && !(resource.GoesBack && RegistryRules.NamespaceOf(resource.Id) != "icicle");

    /// <summary>The Systems of a game, with the first thing each takes that is another on each machine and the first it writes for all.</summary>
    private static IEnumerable<(RegistryEntry<SystemDefinition> Entry, ResourceDefinition? Local, string? Written)> OfTheGame(IRegistry registry) =>
        registry.GetEntries(SystemDefinition.Kind).Where(static entry => entry.Enabled && RegistryRules.NamespaceOf(entry.OverriddenBy ?? entry.Plugin) != "icicle").Select(static entry =>
        {
            var asked = entry.Value.Params.Values;
            return (entry, asked.Select(static param => param.Resource).FirstOrDefault(static resource => resource is not null && IsOfThisMachine(resource)),
                asked.Select(Written).FirstOrDefault(static what => what is not null));
        });

    public static IEnumerable<BuildIssue> Check(IRegistry registry)
    {
        foreach (var (entry, local, written) in OfTheGame(registry))
        {
            if (local is null || written is null) continue;
            var reads = local.IsObject && RegistryRules.NamespaceOf(local.Id) != "icicle"
                ? $"takes {local.Id}, an object that is no part of the World"
                : $"takes {local.Id}, which is another on the machine of each player";
            yield return new("net/not-shared",
                $"The System \"{entry.Id}\" {reads}, and writes {written}: the Worlds of the players would come apart.",
                entry.Plugin, entry.Id, SystemDefinition.Kind.Id, Hint: local.IsObject && RegistryRules.NamespaceOf(local.Id) != "icicle"
                    ? "Keep what it holds in a Component or a Resource. If it is only for the picture or the sound, read it in a System that writes nothing of the game."
                    : "Read it in PlayerInput.Define and put what follows from it into the input, or leave the writing to another System.");
        }
    }

    /// <summary>What a parameter lets a System change for all players; null for nothing.</summary>
    private static string? Written(SystemParam param) => param switch
    {
        { Kind: SystemParamKind.Commands } => "through Commands",
        { QuerySpec: { } query } => query.Terms.FirstOrDefault(static term => term.Access == QueryAccess.Write)?.Component.Id,
        { Resource: { IsState: true } resource, IsWrite: true } => resource.Id,
        { Message: { } message, IsWrite: true } when !OnlyHeard.Contains(message.Id) => $"the Message {message.Id}",
        _ => null,
    };
}

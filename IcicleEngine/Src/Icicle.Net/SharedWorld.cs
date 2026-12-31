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
        "icicle.Assets", "icicle.StartData", "icicle.StepNumber", "icicle.GameClock", "icicle.WorldStreamingRuntime", "icicle.VolumeOverlapState", "icicle.StateTrees",
        "icicle.FixedAnimation", "icicle.Cutscenes", "icicle.NavMesh", "icicle.PhysicsBackend", "icicle.PhysicsWorld", "icicle.PhysicsQueries", "icicle.physics.SyncState",
        "icicle.ragdoll.figures", "icicle.jolt.World", "icicle.water.surface",
    };

    /// <summary>Messages that are only heard here.</summary>
    private static readonly HashSet<string> OnlyHeard = new(StringComparer.Ordinal) { "icicle.PlaySound" };

    public static IEnumerable<BuildIssue> Check(IRegistry registry)
    {
        foreach (var entry in registry.GetEntries(SystemDefinition.Kind))
        {
            if (!entry.Enabled || RegistryRules.NamespaceOf(entry.OverriddenBy ?? entry.Plugin) == "icicle") continue;
            var asked = entry.Value.Params.Values;
            var local = asked.Select(static param => param.Resource).FirstOrDefault(static resource => resource is { IsState: false } && !SameForAll.Contains(resource.Id));
            var written = asked.Select(Written).FirstOrDefault(static what => what is not null);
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

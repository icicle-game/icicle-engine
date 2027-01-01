using Icicle.Core;

namespace Icicle.Net;

/// <summary>
/// Finds the Systems of a game that would make the Worlds of its players come apart, because they write the World by something that is
/// another on each machine. It sees what a System asks for; it does not see a static field, the time of the day, or what one does with
/// the whole World.
/// </summary>
internal static class SharedWorld
{
    public static IEnumerable<BuildIssue> Check(IRegistry registry)
    {
        foreach (var entry in registry.GetEntries(SystemDefinition.Kind))
        {
            if (!entry.Enabled || !IsOfTheGame(entry.OverriddenBy ?? entry.Plugin)) continue;
            if (entry.Value is not { TakesLocal: { } local, WritesForAll: { } written }) continue;
            var isItsOwn = local.IsObject && IsOfTheGame(local.Id);
            yield return new("net/not-shared",
                $"The System \"{entry.Id}\" takes {local.Id}, {(isItsOwn ? "an object that is no part of the World" : "which is another on the machine of each player")}, and writes {written}: the Worlds of the players would come apart.",
                entry.Plugin, entry.Id, SystemDefinition.Kind.Id, Hint: isItsOwn
                    ? "Keep what it holds in a Component or a Resource. If it is only for the picture or the sound, read it in a System that writes nothing of the game."
                    : "Read it in PlayerInput.Define and put what follows from it into the input, or leave the writing to another System.");
        }
    }

    private static bool IsOfTheGame(string id) => RegistryRules.NamespaceOf(id) != "icicle";
}

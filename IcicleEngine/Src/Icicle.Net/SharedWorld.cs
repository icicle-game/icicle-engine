using Icicle.Core;

namespace Icicle.Net;

/// <summary>
/// Finds the Systems of a game that would make the Worlds of its players come apart, because they write the World by something that is
/// another on each machine. It sees what a System asks for; it does not see a static field, the time of the day, or what one does with
/// the whole World.
/// </summary>
internal static class SharedWorld
{
    public static IEnumerable<BuildIssue> Check(App app)
    {
        var ofThePicture = app.GetScheduleReport().Schedules.Where(static schedule => schedule.Id is CoreSchedules.Extract or CoreSchedules.Render)
            .SelectMany(static schedule => schedule.Systems.Select(system => (system.Id, Schedule: schedule.Id))).ToDictionary(static system => system.Id, static system => system.Schedule);
        foreach (var entry in app.Registry.GetEntries(SystemDefinition.Kind))
        {
            if (!entry.Enabled || !IsOfTheGame(entry.OverriddenBy ?? entry.Plugin)) continue;
            if (entry.Value is not { WritesForAll: { } written } system) continue;
            BuildIssue Issue(string why, string hint) => new("net/not-shared",
                $"The System \"{entry.Id}\" {why}, and writes {written}: the Worlds of the players would come apart.", entry.Plugin, entry.Id, SystemDefinition.Kind.Id, Hint: hint);
            if (system.TakesLocal is { } local)
            {
                yield return local.IsObject && IsOfTheGame(local.Id)
                    ? Issue($"takes {local.Id}, an object that is no part of the World",
                        "Keep what it holds in a Component or a Resource. If it is only for the picture or the sound, read it in a System that writes nothing of the game.")
                    : Issue($"takes {local.Id}, which is another on the machine of each player",
                        "Read it in PlayerInput.Define and put what follows from it into the input, or leave the writing to another System.");
            }
            else if (ofThePicture.TryGetValue(entry.Id, out var schedule))
            {
                yield return Issue($"runs in {schedule}, which each machine does for its own picture", "Put it into icicle.update, and leave only what shows the World there.");
            }
            else if (system.IsLocal)
            {
                yield return Issue("is of one machine only, as its definition says", "Take `local` out of its definition, or leave the writing to another System.");
            }
        }
    }

    private static bool IsOfTheGame(string id) => RegistryRules.NamespaceOf(id) != "icicle";
}

using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor;
using Icicle.Host.Native;

namespace Icicle.Cli;

/// <summary>The flags of a command whose settings the Editor describes, which asks for the same.</summary>
internal static class RequestFlags
{
    public static IReadOnlyList<FlagSpec> Of<T>(RequestSettings<T> settings) =>
        [.. settings.All.Select(static setting => new FlagSpec(setting.Flag, setting.Help, setting.Value, IsBoolean: setting.Value is null, Multiple: TypeOf(setting) == "array"))];

    /// <summary>The request that the flags of <paramref name="bag"/> ask for.</summary>
    public static T Read<T>(RequestSettings<T> settings, ParsedFlagBag bag)
    {
        var args = new JsonObject();
        foreach (var setting in settings.All)
        {
            JsonNode? value = TypeOf(setting) switch
            {
                // A switch that is there by default has the flag that turns it off.
                "boolean" => bag.GetBool(setting.Flag) ? !setting.Flag.StartsWith("no-", StringComparison.Ordinal) : null,
                "array" => bag.GetList(setting.Flag) is { } list ? JsonUtil.StringArray(list) : null,
                "integer" => CliFlagParser.WholeNumber(setting.Flag, bag.GetString(setting.Flag)),
                _ => bag.GetString(setting.Flag),
            };
            if (value is null) continue;
            if (JsonSchemaValidator.Validate(value, setting.Schema) is { } mismatch)
                throw CliFlagParser.UsageError($"--{setting.Flag} {mismatch.Message}.");
            args[setting.Name] = value;
        }
        return settings.Of(args);
    }

    /// <summary>Throws for a setting that does not go with the others.</summary>
    public static void Refuse<T>(RequestSettings<T> settings, (string Setting, string Why)? conflict)
    {
        if (conflict is { } found)
            throw CliFlagParser.UsageError($"--{settings.All.First(setting => setting.Name == found.Setting).Flag} {found.Why}.");
    }

    private static string? TypeOf<T>(RequestSetting<T> setting) => (string?)setting.Schema["type"];
}

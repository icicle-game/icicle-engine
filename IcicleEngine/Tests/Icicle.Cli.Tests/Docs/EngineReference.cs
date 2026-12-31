using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.I18n;

namespace Icicle.Cli.Tests.Docs;

/// <summary>What the engine registers, read from an App with every Plugin that a Project can turn on.</summary>
internal sealed class EngineReference
{
    private const string Written = "Written by a test from the engine itself, do not edit.";

    private readonly App _app;
    private readonly IRegistry _registry;
    /// <summary>The switch in the Project Manifest that brings a Plugin; none for one that every Game has.</summary>
    private readonly Dictionary<string, string> _switchOf = new(StringComparer.Ordinal);

    public EngineReference()
    {
        var engine = CliEnginePlugins.Default;
        var game = new PluginDefinition("game");
        IEnumerable<string> With(params IEnumerable<string> on) => PluginResolver.Resolve([App.CoreAppPlugin, StoragePlugin.Instance, .. engine.AlwaysOn, .. engine.Optional.Where(p => on.Contains(p.Name)).Select(static p => PluginRef.From(p))])
            .Plugins.Select(static p => p.Plugin.Name);
        var always = With().ToHashSet(StringComparer.Ordinal);
        foreach (var plugin in engine.Optional) _switchOf[plugin.Name] = plugin.Name;
        // What several bring along belongs to the one that needs no other.
        foreach (var (id, needs) in engine.Optional.Select(plugin => (plugin.Name, Needs: engine.NeedsOf(plugin, game))).OrderBy(static p => p.Needs.Count))
            foreach (var name in With([id, .. needs]))
                if (!always.Contains(name)) _switchOf.TryAdd(name, id);
        _app = App.Create(new AppOptions([StoragePlugin.Instance, .. engine.AlwaysOn, .. engine.Optional.Select(static p => PluginRef.From(p))]));
        _registry = _app.Registry;
    }

    public string Components()
    {
        var text = new StringBuilder($"# Components\n\nThe Components of the engine, with the switch in `project.icicle` that brings them. {Written}\n\nA field that a Scene leaves out has its default; where the table shows none, that is 0, the first of the names, or nothing. A derived Component is written by the engine: a Game reads it, and a Scene does not store it.\n");
        AppendGroups(text, ComponentDefinition.Kind, static (text, definition) =>
        {
            if (definition.IsDerived) text.Append("Derived. ");
            if (definition.Requires.Count > 0) text.Append($"Brings {string.Join(", ", definition.Requires.Select(static r => $"`{r.Id}`"))}.");
            Trim(text);
            if (!definition.IsObject) AppendFields(text, definition.Schema);
        }, static definition => definition.Schema.Description);
        return text.ToString();
    }

    public string ResourcesAndMessages()
    {
        var text = new StringBuilder($"# Resources and Messages\n\n{Written}\n\n## Resources\n\nWhat a World has one of. Those that hold a C# object have no fields here; the page of their module shows what they do.\n");
        AppendGroups(text, ResourceDefinition.Kind, static (text, definition) =>
        {
            if (definition.Schema is { } schema) AppendFields(text, schema);
        }, static definition => definition.Schema?.Description, "###");
        text.Append("\n## Messages\n\nWhat one System tells others.\n");
        AppendGroups(text, MessageDefinition.Kind, static (text, definition) => AppendFields(text, definition.Schema), static definition => definition.Schema.Description, "###");
        return text.ToString();
    }

    public string Systems()
    {
        var text = new StringBuilder($"# Systems\n\nThe Systems of the engine in the order they run, with every Plugin on. {Written}\n\nA System of a Game names them, or the Set in brackets, in `before:` and `after:`. Those without a mark also run in the Editor while nothing plays; *play* marks the others.\n");
        foreach (var schedule in _app.GetScheduleReport().Schedules.Where(static s => s.Systems.Count > 0))
        {
            text.Append($"\n## {schedule.Id}\n\n| System | Reads | Writes | Switch |\n| --- | --- | --- | --- |\n");
            foreach (var system in schedule.Systems)
            {
                var sets = system.Sets.Count > 0 ? $" [{string.Join(", ", system.Sets.Select(static s => $"`{s}`"))}]" : "";
                text.Append($"| `{system.Id}`{sets}{(system.Edit == EditPolicy.Skip ? " *play*" : "")} | {(system.Exclusive ? "the World" : Names(system.Read))} | {(system.Exclusive ? "the World" : Names(system.Write))} | {(_switchOf.TryGetValue(system.Plugin, out var id) ? $"`{id}`" : "")} |\n");
            }
        }
        return text.ToString();
    }

    public string Methods()
    {
        var text = new StringBuilder($"# Methods\n\nWhat an App answers over the Inspection Protocol: `icicle rpc <method>`, a script of `icicle run --script`, and the MCP server call these. {Written}\n\n*read* changes nothing, *write* changes the World or files, *control* changes how the App runs. A published Game has none of them.\n");
        foreach (var group in _registry.GetEntries(InspectionMethodDefinition.Kind).Select(static e => e.Value).OrderBy(static m => m.Id, StringComparer.Ordinal).GroupBy(static m => m.Id.Split('.')[0]))
        {
            text.Append($"\n## {group.Key}\n");
            foreach (var method in group)
            {
                text.Append($"\n### {method.Id}\n\n*{method.Effect.ToWireName()}* {OneLine(method.Summary)}\n");
                AppendProperties(text, method.ParamsSchema, "Parameter");
            }
        }
        return text.ToString();
    }

    public string Console()
    {
        var text = new StringBuilder($"# Console Variables\n\nWhat the command line behind the ` key can change, in the Editor, in a Game started with `icicle desktop`, and in one published with `--dev-console`. A name alone shows the value, a name and a value sets it, and a Game adds its own with `ConsoleVariable` and `ConsoleCommand`. {Written}\n\n| Variable | Value | Default | Meaning |\n| --- | --- | --- | --- |\n");
        foreach (var variable in _registry.GetEntries(ConsoleVariable.Kind).Select(static e => e.Value).OrderBy(static v => v.Id, StringComparer.Ordinal))
            text.Append($"| `{variable.Id}` | {TypeOf(variable.Field.JsonSchema)} | {Default(variable.Field.JsonSchema)} | {OneLine(variable.Description)} |\n");
        return text.ToString();
    }

    public static string Settings()
    {
        var engine = CliEnginePlugins.Default;
        var text = new StringBuilder($"# Plugins in project.icicle\n\nA table turns an Optional Plugin on, and its keys are the options:\n\n```toml\n[plugins.\"icicle.audio\"]\n\n[plugins.\"icicle.physics.jolt\"]\nmaxBodies = 20000\n```\n\nThe Editor writes these tables in **File ▸ Project Settings…**. {Written}\n\n## Optional Plugins\n");
        foreach (var plugin in engine.Optional.OrderBy(static p => p.Name, StringComparer.Ordinal)) Append(plugin);
        text.Append("\n## Plugins that are always on\n\nThey take a table only to be given options.\n");
        foreach (var plugin in PluginResolver.Resolve([App.CoreAppPlugin, .. engine.AlwaysOn]).Plugins.Select(static p => p.Plugin).Where(static p => p.ConfigSchema is not null).OrderBy(static p => p.Name, StringComparer.Ordinal)) Append(plugin);
        return text.ToString();

        void Append(IPlugin plugin)
        {
            text.Append($"\n### {plugin.Name}\n\n{(MessageCatalog.EnUs.TryGet("pluginHints", plugin.Name, out var hint) ? hint : plugin.Summary)}\n");
            if (plugin.ConfigSchema is { } options) AppendProperties(text, options, "Option");
        }
    }

    public static async Task<string> CommandsAsync()
    {
        static async Task<string> HelpAsync(params string[] args)
        {
            using var output = new StringWriter();
            await CliApp.RunAsync(args, new CliIo(output, output));
            return output.ToString().ReplaceLineEndings("\n").TrimEnd();
        }
        var text = new StringBuilder($"# Commands\n\nWhat `icicle <command> --help` prints. {Written}\n");
        foreach (var name in (await HelpAsync("--help")).Split('\n').Where(static line => line.StartsWith("icicle ", StringComparison.Ordinal)).Select(static line => line.Split(' ')[1]))
            text.Append($"\n## {name}\n\n```text\n{await HelpAsync(name, "--help")}\n```\n");
        return text.ToString();
    }

    private void AppendGroups<T>(StringBuilder text, RegistryKind<T> kind, Action<StringBuilder, T> append, Func<T, string?> summary, string heading = "##") where T : class, IIdentified
    {
        var bySwitch = _registry.GetEntries(kind).GroupBy(entry => _switchOf.GetValueOrDefault(entry.Plugin, "")).OrderBy(static group => group.Key, StringComparer.Ordinal);
        foreach (var group in bySwitch)
        {
            text.Append($"\n{heading} {(group.Key.Length == 0 ? "In every Game" : $"With `[plugins.\"{group.Key}\"]`")}\n");
            foreach (var entry in group.OrderBy(static entry => entry.Id, StringComparer.Ordinal))
            {
                text.Append($"\n{heading}# {entry.Id}\n\n");
                if (summary(entry.Value) is { } said) text.Append($"{OneLine(said)} ");
                append(text, entry.Value);
                Trim(text);
            }
        }
    }

    private static void AppendFields(StringBuilder text, ComponentSchema schema)
    {
        if (schema.Fields.Count == 0) return;
        Trim(text);
        text.Append("\n| Field | Value | Default | Meaning |\n| --- | --- | --- | --- |\n");
        foreach (var field in schema.Fields)
            text.Append($"| `{field.Name}` | {TypeOf(field.Field.JsonSchema)} | {Default(field.Field.JsonSchema)} | {OneLine(field.Field.JsonSchema["description"]?.GetValue<string>() ?? "")} |\n");
    }

    private static void AppendProperties(StringBuilder text, JsonObject schema, string column)
    {
        if (schema["properties"] is not JsonObject { Count: > 0 } properties) return;
        var required = (schema["required"] as JsonArray)?.Select(static name => name!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
        text.Append($"\n| {column} | Value | Default | Meaning |\n| --- | --- | --- | --- |\n");
        foreach (var (name, node) in properties)
        {
            var property = node as JsonObject ?? [];
            text.Append($"| `{name}`{(required.Contains(name) ? " (needed)" : "")} | {TypeOf(property)} | {Default(property)} | {OneLine(property["description"]?.GetValue<string>() ?? "")} |\n");
        }
    }

    private static string Default(JsonObject schema) => schema["default"] is not { } value || IsEntity(schema) ? "" : $"`{Shown(value).Replace("|", "\\|", StringComparison.Ordinal)}`";

    /// <summary>JSON with numbers as they were written: 0.05, not the double nearest to that float.</summary>
    private static string Shown(JsonNode value) => value switch
    {
        JsonArray list => $"[{string.Join(", ", list.Select(static one => Shown(one!)))}]",
        JsonValue one when JsonSchemaValidator.TryGetDouble(one, out var number) && (float)number is var single && (double)single == number => single.ToString("R", CultureInfo.InvariantCulture),
        _ => JsonUtil.ToCompactJson(value),
    };

    private static bool IsEntity(JsonObject schema) => (schema["anyOf"] ?? schema["oneOf"]) is JsonArray { Count: 2 } any && any[0] is JsonObject number && number["type"]?.ToString() == "integer" && any[1]?["type"]?.ToString() == "string";

    /// <summary>A JSON Schema in the words of an author.</summary>
    private static string TypeOf(JsonObject schema)
    {
        var meta = schema["x-icicle"] as JsonObject;
        if (IsEntity(schema)) return "Entity";
        if (schema["enum"] is JsonArray names) return string.Join(", ", names.Select(static name => $"`{JsonUtil.ToCompactJson(name).Trim('"')}`"));
        if (meta?["flags"] is JsonObject bits) return $"sum of flags: {string.Join(", ", bits.Select(static flag => $"{flag.Value} `{flag.Key}`"))}";
        if (schema["const"] is { } only) return $"`{JsonUtil.ToCompactJson(only).Trim('"')}`";
        if ((schema["anyOf"] ?? schema["oneOf"]) is JsonArray any) return string.Join(" or ", any.Select(static one => TypeOf((JsonObject)one!)));
        var word = schema["type"] switch
        {
            JsonArray several => string.Join(" or ", several.Select(static one => Word(one!.GetValue<string>()))),
            { } one => Word(one.GetValue<string>()),
            null => "any",
        };
        if (schema["items"] is JsonObject items)
            word = schema["maxItems"]?.GetValue<int>() is { } count && schema["minItems"]?.GetValue<int>() == count ? $"{count} × {TypeOf(items)}" : $"list of {TypeOf(items)}";
        if (meta?["asset"] is { } asset) word = $"`{asset.GetValue<string>()}` Asset";
        // The ends of what 32 bits hold are no limit an author has to know, except that nothing is below 0.
        var most = schema["maximum"] is { } top && top.ToString() is not ("4294967295" or "2147483647") && !(JsonSchemaValidator.TryGetDouble(top, out var limit) && limit > 1e12) ? top : null;
        var least = schema["minimum"] is { } bottom && bottom.ToString() is not "-2147483648" ? bottom : null;
        var range = (least, most) switch
        {
            (not null, not null) => $", {Shown(least)} to {Shown(most)}",
            (not null, null) => $", at least {Shown(least)}",
            (null, not null) => $", at most {Shown(most)}",
            _ => "",
        };
        return $"{word}{range}{(meta?["unit"] is { } unit ? $", in {unit.GetValue<string>()}" : "")}{(meta?["color"] is not null ? ", a color" : "")}";
    }

    private static string Word(string type) => type switch { "boolean" => "true or false", "string" => "text", "object" => "table", "integer" => "whole number", _ => type };

    private static string Names(IReadOnlyList<string> ids) => string.Join(", ", ids.Select(static id => $"`{id}`"));

    private static string OneLine(string text) => text.ReplaceLineEndings(" ").Replace("|", "\\|", StringComparison.Ordinal).Replace("<", "\\<", StringComparison.Ordinal).Trim();

    private static void Trim(StringBuilder text)
    {
        while (text.Length > 0 && text[^1] is ' ' or '\n') text.Length--;
        text.Append('\n');
    }
}

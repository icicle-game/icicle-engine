using Icicle.Core;
using Icicle.Host.Native;

namespace Icicle.Cli.Mcp;

/// <summary>Subcommand entry point for <c>icicle mcp</c>.</summary>
public static class McpCli
{
    public static IReadOnlyList<FlagSpec> Flags { get; } =
    [
        new("url", "A running App's endpoint; auto or auto/<appId> reads it from the Project's .icicle/endpoint.json", "<endpoint>"),
        new("read-only", "Refuses write and control methods", IsBoolean: true),
        new("timeout", "How long to wait for each answer", "<ms>"),
        .. LaunchFlags.Start,
    ];

    public static string Usage { get; } =
        "Usage: icicle mcp <projectDir | Game.cs> [flags]\n" +
        "       icicle mcp --url <endpoint> [projectDir | Game.cs] [flags]\n" +
        CliFlagParser.FormatUsage(Flags) + "\n";

    /// <param name="equip">Adds what the caller gives every App it opens, such as the engine Plugins; it also equips the Apps of <c>icicle_run</c>.</param>
    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextReader input,
        TextWriter output,
        TextWriter error,
        Func<AppLaunchInputs, AppLaunchInputs>? equip = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (CliFlagParser.HasHelpFlag(args))
        {
            await output.WriteAsync(Usage).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        McpOptions parsed;
        try
        {
            parsed = ParseArgs(args);
        }
        catch (IcicleError ex)
        {
            await error.WriteAsync($"{ex.Message}\n{Usage}").ConfigureAwait(false);
            await error.FlushAsync(cancellationToken).ConfigureAwait(false);
            return 2;
        }

        try
        {
            await using var handle = await McpServer.ServeAsync(
                parsed with
                {
                    App = parsed.App is { } app && equip is not null ? equip(app) : parsed.App,
                    Input = input,
                    Output = output,
                },
                cancellationToken).ConfigureAwait(false);
            await handle.Closed.ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex)
        {
            var runErr = HeadlessRunner.ToRunError(ex);
            await error.WriteAsync($"{runErr.Message}\n").ConfigureAwait(false);
            await error.FlushAsync(cancellationToken).ConfigureAwait(false);
            return HeadlessRunner.ExitCodeOf(runErr.Kind);
        }
    }

    /// <summary>Parses CLI arguments into <see cref="McpOptions"/>; throws <c>icicle.invalid_input</c> on bad input.</summary>
    public static McpOptions ParseArgs(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var bag = CliFlagParser.ParseArgs(args, Flags);

        var url = bag.GetString("url");
        var readOnly = bag.GetBool("read-only");
        var timeoutMs = CliFlagParser.WholeNumber("timeout", bag.GetString("timeout"));
        TimeSpan? timeout = timeoutMs.HasValue ? TimeSpan.FromMilliseconds(timeoutMs.Value) : null;

        if (bag.Positionals.Count > 1)
            throw CliFlagParser.UsageError($"Unexpected arguments: {string.Join(' ', bag.Positionals.Skip(1))}.");

        var project = bag.Positionals.Count == 1 ? bag.Positionals[0] : null;
        if (project is null)
        {
            if (url is null)
                throw CliFlagParser.UsageError("Name the Project, or a running App's --url.");
            if (LaunchFlags.Start.Any(flag => bag.HasAny(flag.Name)))
                throw CliFlagParser.UsageError("App flags need the Project.");
            return new McpOptions
            {
                Url = url,
                ReadOnly = readOnly,
                Timeout = timeout,
            };
        }

        return new McpOptions
        {
            Project = project,
            Url = url,
            ReadOnly = readOnly,
            Timeout = timeout,
            App = LaunchFlags.ParseStart(bag, project),
        };
    }
}

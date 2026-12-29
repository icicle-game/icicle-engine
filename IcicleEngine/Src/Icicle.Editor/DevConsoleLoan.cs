using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace Icicle.Editor;

/// <summary>Opens the Dev Console of an App that a Panel shows, and lends it the keyboard of the native window.</summary>
internal static class DevConsoleLoan
{
    private const int LookMs = 100;

    // The loan that holds the keyboard of a native window, by the App whose window it is.
    private static readonly ConditionalWeakTable<AppSession, Loan> Current = new();

    private sealed record Loan(AppSession App);

    /// <summary>
    /// Ends once the console is open. The keyboard comes back when the console closes, and the console closes when something else
    /// takes the keyboard, such as any press of the pointer.
    /// </summary>
    public static async Task OpenAsync(AppSession main, AppSession app, string window)
    {
        var loan = new Loan(app);
        var before = Current.TryGetValue(main, out var held) ? held : null;
        Current.AddOrUpdate(main, loan);
        if (before is not null && before.App.Id != app.Id) await CloseAsync(before.App);
        await app.CallAsync("console.open", new JsonObject { ["window"] = window });
        try
        {
            // Nothing of the native window is inside, so every press goes to the Editor.
            await main.CallAsync("host.set_input_focus", new JsonObject
            {
                ["appId"] = app.Id,
                ["window"] = window,
                ["rect"] = new JsonObject { ["x"] = -1.0, ["y"] = -1.0, ["width"] = 1.0, ["height"] = 1.0 },
            });
        }
        catch
        {
            await CloseAsync(app);
            throw;
        }
        EditorAsync.Track(TakeBackAsync(main, app, loan), "viewport.dev_console");
    }

    private static async Task TakeBackAsync(AppSession main, AppSession app, Loan loan)
    {
        bool Holds() => Current.TryGetValue(main, out var now) && ReferenceEquals(now, loan);
        try
        {
            while (true)
            {
                await Task.Delay(LookMs);
                if (!Holds()) return;
                var host = await main.CallAsync("host.window") as JsonObject;
                var lent = host?["inputFocus"] is JsonObject focus && JsonNodeHelpers.TryGetString(focus["appId"], out var id) && id == app.Id;
                if (!Holds()) return;
                if (!lent)
                {
                    await CloseAsync(app);
                    return;
                }
                if ((await app.CallAsync("console.state") as JsonObject)?["window"] is null) break;
            }
        }
        catch
        {
            // The App is gone or being replaced: its console is too.
            if (Holds()) await GiveBackAsync(main);
            throw;
        }
        if (Holds()) await GiveBackAsync(main);
    }

    private static Task GiveBackAsync(AppSession main) => main.CallAsync("host.set_input_focus", new JsonObject { ["appId"] = null });

    private static Task CloseAsync(AppSession app) => app.CallAsync("console.open", new JsonObject { ["window"] = null });
}

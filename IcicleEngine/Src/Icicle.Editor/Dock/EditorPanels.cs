using System.Text.Json.Nodes;
using Icicle.Editor.Commands;

namespace Icicle.Editor.Dock;

/// <summary>
/// The Editor's panels in dispatch order. Every lifecycle event reaches each listed panel in that order,
/// so a new panel takes part by being listed.
/// </summary>
public sealed class EditorPanels(IReadOnlyList<DockPanel> panels, Func<string, bool> visible)
{
    public void Register(EditorCommandRegistry registry)
    {
        foreach (var p in panels) p.Content.Register(registry);
    }

    public void Configure(JsonObject settings)
    {
        foreach (var p in panels) p.Content.Configure(settings);
    }

    /// <summary>Starts every panel's reset before awaiting any of them.</summary>
    public Task OpenedAsync() => Task.WhenAll([.. panels.Select(static p => p.Content.OpenedAsync())]);

    public void Frame(double dt, double now)
    {
        foreach (var p in panels) p.Content.Frame(new PanelFrame(dt, now, visible(p.Spec.Id)));
    }

    public void WorldChanged(AppSession app, IReadOnlySet<string>? components)
    {
        foreach (var p in panels) p.Content.WorldChanged(app, components);
    }

    /// <summary>Starts every panel's cancel before awaiting any of them.</summary>
    public Task CancelGesturesAsync() => Task.WhenAll([.. panels.Select(static p => p.Content.CancelGesturesAsync())]);

    public Task FlushAsync() => Task.WhenAll([.. panels.Select(static p => p.Content.FlushAsync())]);

    public void State(JsonObject state)
    {
        foreach (var p in panels) p.Content.State(state);
    }
}

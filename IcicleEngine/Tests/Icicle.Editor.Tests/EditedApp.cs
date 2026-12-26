using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.UI;

namespace Icicle.Editor.Tests;

/// <summary>
/// A real App whose Project is in memory, with the session, catalogue and commands an Editor edits it through: a test
/// sees the answers the engine gives, not ones it wrote itself.
/// </summary>
internal sealed class EditedApp : IAsyncDisposable
{
    private double _now;

    private EditedApp(App app, MemoryAssetSource files)
    {
        App = app;
        Files = files;
        Main = new AppSession(new AppSessionOptions("main", _ => app.Inspection!.CreateHandler(), Selection, () => _now));
        Assets = new AssetCatalogue(Main);
        Services = new CorePanelTestHarness.StubServices(Selection, (_, method, p) => Main.CallAsync(method, p));
        Commands = new EditorCommandRegistry(() => Services, () => Main.Undo);
    }

    public App App { get; }
    public MemoryAssetSource Files { get; }
    public SelectionModel Selection { get; } = new();
    public AppSession Main { get; }
    public AssetCatalogue Assets { get; }
    public CorePanelTestHarness.StubServices Services { get; }
    public EditorCommandRegistry Commands { get; }
    public double Now => _now;

    /// <summary>Starts an App with <paramref name="plugins"/> over <paramref name="files"/>; like an editing session it gives new files Asset Ids.</summary>
    public static async Task<EditedApp> StartAsync(Dictionary<string, string> files, params PluginRef[] plugins)
    {
        var source = MemoryAssetSource.FromText("test.files", files);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, .. plugins, new PluginDefinition("test.project", register: [source])],
            Host: new EditHost(),
            Mode: AppMode.Edit));
        await app.StartAsync();
        var edited = new EditedApp(app, source);
        await edited.Assets.PullAsync();
        return edited;
    }

    /// <summary>Runs <paramref name="frame"/>, a frame of the Editor, and a Step of the App by turns until <paramref name="shown"/>.</summary>
    public async Task UntilAsync(Func<bool> shown, Action frame)
    {
        for (var deadline = Environment.TickCount64 + 5000; !shown();)
        {
            Assert.True(Environment.TickCount64 < deadline, "The Editor never showed it.");
            _now += AppSession.StatsMs;
            frame();
            App.Step(0);
            await Task.Delay(1);
        }
    }

    public async Task RunAsync(string command, JsonObject? args = null)
    {
        var ran = await Commands.RunAsync(command, args, CommandSource.Protocol);
        Assert.True(ran.Ok, $"{command}: {string.Join("; ", Services.Toasts.Select(static t => t.Detail))}");
    }

    public string Text(string path)
    {
        Assert.True(Files.TryGetText(path, out var text), $"There is no \"{path}\".");
        return text;
    }

    public static BuildContext Context() =>
        new(CorePanelTestHarness.DefaultTokens(), MessageCatalog.EnUs, static id => new UiTooltip(id));

    public static UiNode? Find(UiNode? node, string key) =>
        node is null || node.Key == key ? node : node.Children?.Select(child => Find(child, key)).FirstOrDefault(static found => found is not null);

    /// <summary>All text under a node, in order.</summary>
    public static string TextOf(UiNode? node) =>
        node is null ? "" : string.Join(' ', [node.Text?.PlainText ?? "", .. (node.Children ?? []).Select(TextOf)]);

    public static void Click(UiNode? node)
    {
        Assert.NotNull(node?.OnClick);
        node.OnClick(new UiPointerEvent(node.Key ?? "", node.Key ?? "", null, 0, 0, 0, InputModifier.None, 1, () => { }, _ => { }));
    }

    public ValueTask DisposeAsync() => App.DisposeAsync();

    private sealed class EditHost : IHost
    {
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 1;
        public bool AssignIds => true;
    }
}

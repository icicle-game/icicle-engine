using System.Text.Json.Nodes;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;

namespace Icicle.Editor.Tests;

public sealed class ProjectSessionSecurityTests
{
    private sealed class MinimalSession : IProjectSession
    {
        public IReadOnlyList<string> Templates => ["3d"];
        public string Home => "/home/dev";
        public bool SupportsPublish => true;
        public List<NewProject> Created { get; } = [];

        public Task<OpenedProject> OpenAsync(string dir) => Task.FromResult(new OpenedProject(dir));
        public Task<string?> CreateAsync(NewProject project)
        {
            Created.Add(project);
            return Task.FromResult<string?>($"{project.Location}/{project.Name}");
        }
        public Task CloseAsync() => Task.CompletedTask;
        public Task<IReadOnlyList<bool>> ExistsAsync(IReadOnlyList<string> paths) =>
            Task.FromResult<IReadOnlyList<bool>>(paths.Select(_ => true).ToArray());
        public Task<BrowseResult> BrowseAsync(string dir) =>
            Task.FromResult(new BrowseResult(null, []));
        public Task<PublishProjectResult> PublishAsync(PublishProjectRequest request) =>
            Task.FromResult(new PublishProjectResult(request.Target, request.OutDir, $"{request.OutDir}/out", 0));
    }

    private sealed class MinimalHost(IProjectSession session) : IProjectsHost
    {
        public IProjectSession Session => session;
        public IUserPreferenceStore? Preferences => null;
        public string? Current() => "/home/dev/open";
        public async Task MoveToAsync(Func<Task<OpenedProject?>> swap) => await swap();
        public Task<bool> GoOnAsync(CommandContext ctx) => Task.FromResult(true);
        public string? Keys(string commandId) => null;
        public void Run(string commandId, JsonObject? args = null) { }
        public void Rebuild() { }
    }

    private sealed class MinimalServices(ISelectionStore selection) : IEditorServices
    {
        public ISelectionStore Selection => selection;
        public string World => "default";
        public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) =>
            Task.FromResult<JsonNode?>(new JsonObject());
        public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec) =>
            Task.FromResult((false, default(T)));
        public Task<string?> InputBoxAsync(InputBoxSpec spec) => Task.FromResult<string?>(null);
        public void Status(Func<MessageCatalog, string> receipt) { }
        public void Toast(EditorToast toast) { }
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("   ")]
    public async Task ProjectNewAndPublishRejectDotAndBlankNames(string badName)
    {
        var session = new MinimalSession();
        var controller = new ProjectController(new MinimalHost(session));
        var selection = new SelectionModel();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var services = new MinimalServices(selection);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        controller.Register(registry);

        var created = await registry.RunAsync("project.new", new JsonObject
        {
            ["template"] = "3d",
            ["name"] = badName,
            ["location"] = "/home/dev",
        });
        Assert.False(created.Ok);
        Assert.Equal(CommandErrorCodes.InvalidArgs, created.Code);
        Assert.Empty(session.Created);

        var published = await registry.RunAsync("project.publish", new JsonObject
        {
            ["target"] = "web",
            ["name"] = badName,
            ["outDir"] = "/tmp/out",
        });
        Assert.False(published.Ok);
        Assert.Equal(CommandErrorCodes.InvalidArgs, published.Code);
    }
}

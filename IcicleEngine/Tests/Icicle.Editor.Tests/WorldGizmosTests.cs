using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Selection;
using Icicle.Editor.Viewport;

namespace Icicle.Editor.Tests;

public sealed class WorldGizmosTests
{
    /// <summary>An App that remembers which lines it was last sent.</summary>
    private sealed class Lines : IVersionedRpcTransport
    {
        public long ChangeVersion { get; set; } = 1;
        public string Drawn { get; private set; } = "";

        public Task<JsonNode?> CallNodeAsync(string method, JsonNode? parameters = null, CancellationToken cancellationToken = default)
        {
            Assert.Equal("render.debug_draw", method);
            Drawn = string.Join(' ', parameters!["shapes"]!.AsArray());
            return Task.FromResult<JsonNode?>(null);
        }

        public Task<string?> SendRawAsync(string message, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private readonly Lines _lines = new();
    private readonly AppSession _app;
    private readonly WorldGizmos _gizmos;
    private readonly EditorTaskPump _pump = new();
    private ulong[] _selected = [1];
    private int _revision;
    private int _reads;
    private double _now;
    private Func<Task<JsonArray>> _read = static () => Rows(1);

    public WorldGizmosTests()
    {
        _app = new AppSession(new AppSessionOptions("main", _ => _lines.SendRawAsync, new SelectionModel(), () => _now));
        _gizmos = new WorldGizmos(
            new((_, _) => { _reads++; return _read(); }, static (rows, _) => rows, () => _revision),
            new(static (_, _) => Rows(9), static (rows, _) => rows));
    }

    private static Task<JsonArray> Rows(int row) => Task.FromResult(new JsonArray(row));

    /// <summary>What is drawn after one more frame, of the gizmo that the test reads for and of another one.</summary>
    private string Frame()
    {
        _now += 16.0;
        _pump.RunScoped(() => _gizmos.Frame(_app, _selected, _now));
        _pump.Drain();
        _pump.RunScoped(() => _gizmos.Draw(_app.LeaseLayer("test", "lines"), ["main"], _selected, []));
        _pump.Drain();
        return _lines.Drawn;
    }

    [Theory]
    [InlineData(IcicleErrorCodes.Busy)]
    [InlineData(IcicleErrorCodes.Timeout)]
    [InlineData(IcicleErrorCodes.Disconnected)]
    public void AfterAFailureThatMayPassWhatWasDrawnStaysAndIsReadAgain(string code)
    {
        Assert.Equal("1 9", Frame());
        _read = () => Task.FromException<JsonArray>(new IcicleError(code, "not now"));
        _lines.ChangeVersion++;
        Assert.Equal("1 9", Frame());
        Assert.Equal("1 9", Frame());
        Assert.Equal(3, _reads);

        _read = static () => Rows(2);
        Assert.Equal("2 9", Frame());
        Assert.Equal("2 9", Frame());
        Assert.Equal(4, _reads);
    }

    [Fact]
    public void AGizmoThatCannotBeReadIsLeftOutUntilSomethingChanges()
    {
        Assert.Equal("1 9", Frame());
        _read = static () => Task.FromException<JsonArray>(new IcicleError(IcicleErrorCodes.MethodNotFound, "no such method"));
        _lines.ChangeVersion++;
        Assert.Equal("9", Frame());
        Assert.Equal("9", Frame());
        Assert.Equal(2, _reads);

        _read = static () => Rows(2);
        _selected = [2];
        Assert.Equal("2 9", Frame());
        _read = static () => Rows(3);
        _revision++;
        Assert.Equal("3 9", Frame());
    }

    [Fact]
    public void AChangeThatIsToldDuringAReadIsReadAfterIt()
    {
        var early = new TaskCompletionSource<JsonArray>();
        _read = () => early.Task;
        Assert.Equal("", Frame());
        _gizmos.Changed();
        _read = static () => Rows(2);
        early.SetResult(new JsonArray(1));
        Frame();
        Assert.Equal("2 9", Frame());
        Frame();
        Assert.Equal(2, _reads);
    }

    [Fact]
    public void NothingOfTheOldWorldIsDrawnInTheNextOne()
    {
        Assert.Equal("1 9", Frame());
        var (old, next) = (new TaskCompletionSource<JsonArray>(), new TaskCompletionSource<JsonArray>());
        _read = () => old.Task;
        _lines.ChangeVersion++;
        Assert.Equal("1 9", Frame());

        _gizmos.Forget();
        _read = () => next.Task;
        Assert.Equal("", Frame());
        old.SetResult(new JsonArray(2));
        Assert.Equal("", Frame());
        next.SetResult(new JsonArray(3));
        Assert.Equal("3 9", Frame());
    }
}

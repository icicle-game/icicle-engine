using Icicle.Editor.Dock;
using Icicle.UI;

namespace Icicle.Editor.Tests;

/// <summary>What fails in the background of a test on <see cref="RealAppRig"/> fails the test.</summary>
public sealed class RealAppRigTests
{
    private sealed class FailingPanel : IEditorPanel
    {
        private bool _failed;

        public UiNode Build(BuildContext ctx)
        {
            if (!_failed) EditorAsync.Track(Task.FromException(new InvalidOperationException("Broken.")), "panel.build");
            _failed = true;
            return new UiNode { Key = "failing" };
        }
    }

    [Fact]
    public async Task WorkThatABuildStartedIsHeardOf()
    {
        await using var rig = new RealAppRig();
        await rig.StartAsync();
        rig.Show(("failing", new FailingPanel()));
        await rig.FrameAsync();

        Assert.Equal("panel.build: Broken.", Assert.Single(rig.Failures));
        rig.Failures.Clear();
    }

    [Fact]
    public async Task WorkThatFailsAfterTheLastFrameIsHeardOf()
    {
        var rig = new RealAppRig();
        await rig.StartAsync();
        rig.Run(static () => EditorAsync.Track(Task.FromException(new InvalidOperationException("Broken.")), "last"));

        await Assert.ThrowsAsync<Xunit.Sdk.EmptyException>(async () => await rig.DisposeAsync());
    }
}

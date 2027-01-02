using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Host.Browser;

namespace Icicle.Hosts.Tests;

/// <summary>
/// What a game gets from its page and does to it, through the shipped <c>icicle-browser.js</c>: the same whether the game runs
/// on the page or in a worker. The canvas is shown at (10, 20) with 400 x 300 CSS pixels, two device pixels each.
/// </summary>
public abstract class BrowserPageContractTests : IDisposable
{
    private protected readonly NodeBridge _node;
    private protected readonly IBrowserBridge _bridge;
    private readonly BrowserInput _input;
    private readonly BrowserCanvasMetrics _shown;

    private protected BrowserPageContractTests(bool threaded)
    {
        _bridge = _node = new NodeBridge(threaded);
        _input = new BrowserInput(_node);
        _shown = _bridge.CanvasAttach("main", "#icicle-canvas", syncDpr: true);
        _input.AttachWindow("main", "#icicle-canvas");
    }

    public void Dispose()
    {
        _input.Dispose();
        _node.Dispose();
    }

    private string? PageText(string code) => (string?)_node.Page(code);

    private void AssertInput(params HostInputEvent[] expected) => Assert.Equal(expected, _input.Drain());

    [Fact]
    public void PointersAndTheWheelArriveInPixelsOfTheCanvas()
    {
        _node.Page("""
            fire(canvas, "pointerdown", { pointerId: 3, clientX: 60, clientY: 45, button: 0, buttons: 1, shiftKey: true });
            fire(canvas, "pointermove", { pointerId: 3, clientX: 61, clientY: 45, button: 2, buttons: 3 });
            fire(canvas, "pointermove", { pointerId: 3, clientX: 62, clientY: 46, button: -1, buttons: 3 });
            fire(canvas, "pointermove", { pointerId: 3, clientX: 62, clientY: 46, button: 2, buttons: 1 });
            fire(canvas, "pointerup", { pointerId: 3, clientX: 62, clientY: 46, button: 0, buttons: 0 });
            fire(canvas, "pointerdown", { pointerId: 4, clientX: 10, clientY: 20, button: 0, buttons: 1 });
            fire(canvas, "pointercancel", { pointerId: 4, clientX: 10, clientY: 20, button: 0, buttons: 0 });
            fire(canvas, "wheel", { clientX: 60, clientY: 45, deltaX: -50, deltaY: 100, deltaMode: 0, ctrlKey: true });
            fire(canvas, "wheel", { clientX: 60, clientY: 45, deltaX: 0, deltaY: -3, deltaMode: 1 });
            """);
        AssertInput(
            new PointerInputEvent("main", PointerPhase.Down, 3, 100, 50, 0, 1, InputModifier.Shift),
            new PointerInputEvent("main", PointerPhase.Down, 3, 102, 50, 2, 3),
            new PointerInputEvent("main", PointerPhase.Move, 3, 104, 52, -1, 3),
            new PointerInputEvent("main", PointerPhase.Up, 3, 104, 52, 2, 1),
            new PointerInputEvent("main", PointerPhase.Up, 3, 104, 52, 0, 0),
            new PointerInputEvent("main", PointerPhase.Down, 4, 0, 0, 0, 1),
            new PointerInputEvent("main", PointerPhase.Cancel, 4, 0, 0, 0, 0),
            new WheelInputEvent("main", 100, 50, 0.5, -1, InputModifier.Control),
            new WheelInputEvent("main", 100, 50, 0, 1));
        Assert.Equal(4, (int)_node.Page("return canvas.captured")!);
    }

    [Fact]
    public void KeysTouchesAndDroppedFilesArrive()
    {
        _node.Page("""
            fire(canvas, "keydown", { code: "KeyQ", key: "a", altKey: true });
            fire(canvas, "keydown", { code: "KeyQ", key: "a", repeat: true });
            fire(canvas, "keydown", { code: "KeyN", key: "Process", isComposing: true });
            fire(canvas, "keyup", { code: "KeyQ", key: "a", metaKey: true });
            const touch = (identifier, clientX) => ({ changedTouches: [{ identifier, clientX, clientY: 20 }] });
            fire(canvas, "touchstart", touch(7, 60));
            fire(canvas, "touchmove", touch(7, 70));
            fire(canvas, "touchend", touch(7, 80));
            fire(canvas, "touchcancel", touch(8, 60));
            """);
        AssertInput(
            new KeyInputEvent("main", KeyPhase.Down, "KeyQ", "a", false, InputModifier.Alt),
            new KeyInputEvent("main", KeyPhase.Down, "KeyQ", "a", true),
            new KeyInputEvent("main", KeyPhase.Up, "KeyQ", "a", false, InputModifier.Meta),
            new TouchInputEvent("main", TouchPhase.Start, 7, 100, 0),
            new TouchInputEvent("main", TouchPhase.Move, 7, 120, 0),
            new TouchInputEvent("main", TouchPhase.End, 7, 140, 0),
            new TouchInputEvent("main", TouchPhase.Cancel, 8, 100, 0));

        _node.Page("""fire(canvas, "drop", { clientX: 60, clientY: 45, dataTransfer: { files: [{ name: "a.png" }, { name: "b.txt" }] } });""");
        var drop = Assert.IsType<DropInputEvent>(Assert.Single(_input.Drain()));
        Assert.Equal((100, 50, "a.png b.txt"), (drop.X, drop.Y, string.Join(' ', drop.Paths)));
    }

    [Fact]
    public void AnOpenTextFieldTakesTextAndCompositionsAtItsPlaceOnThePage()
    {
        _input.SetImeState("main", new HostImeState((100, 50, 80, 24)));
        Assert.Equal("60px 45px 40px 12px", PageText("""
            const { left, top, width, height } = document.body.children[0].style;
            return [left, top, width, height].join(" ");
            """));
        _node.Page("""
            const field = document.activeElement;
            if (field !== document.body.children[0]) throw new Error("The text field has no focus.");
            fire(field, "input", { data: "hi" });
            fire(field, "compositionstart", { data: "" });
            fire(field, "compositionupdate", { data: "ni" });
            fire(field, "compositionend", { data: "你" });
            fire(field, "compositionstart", { data: "" });
            fire(field, "compositionend", { data: "" });
            fire(field, "keydown", { code: "Enter", key: "Enter" });
            """);
        AssertInput(
            new TextInputEvent("main", "hi"),
            new ImeInputEvent("main", ImePhase.Start, ""),
            new ImeInputEvent("main", ImePhase.Update, "ni", 2),
            new ImeInputEvent("main", ImePhase.Commit, "你"),
            new ImeInputEvent("main", ImePhase.Start, ""),
            new ImeInputEvent("main", ImePhase.Cancel, ""),
            new KeyInputEvent("main", KeyPhase.Down, "Enter", "Enter"));

        _input.SetImeState("main", null);
        Assert.True((bool)_node.Page("return document.activeElement === canvas")!);
    }

    [Fact]
    public void LatinTextIsTypedWithoutAnInputMethodAndItsKeysDoNothingElseOnThePage()
    {
        // From a text field, which had the input method.
        _input.SetImeState("main", new HostImeState((0, 0, 1, 1)));
        _input.SetImeState("main", new HostImeState((0, 0, 1, 1), Latin: true));
        Assert.Equal("true,true,true,false,false,true", PageText("""
            if (document.activeElement !== canvas) throw new Error("The canvas has no focus.");
            const taken = (key, more) => fire(canvas, "keydown", { code: key, key, ...more }).defaultPrevented;
            return [taken("a"), taken("/"), taken("Tab"), taken("c", { ctrlKey: true }), taken("F5"), taken("@", { ctrlKey: true, altKey: true, getModifierState: (name) => name === "AltGraph" })].join();
            """));
        AssertInput(
            new KeyInputEvent("main", KeyPhase.Down, "a", "a"),
            new TextInputEvent("main", "a"),
            new KeyInputEvent("main", KeyPhase.Down, "/", "/"),
            new TextInputEvent("main", "/"),
            new KeyInputEvent("main", KeyPhase.Down, "Tab", "Tab"),
            new KeyInputEvent("main", KeyPhase.Down, "c", "c", false, InputModifier.Control),
            new KeyInputEvent("main", KeyPhase.Down, "F5", "F5"),
            new KeyInputEvent("main", KeyPhase.Down, "@", "@", false, InputModifier.Control | InputModifier.Alt),
            new TextInputEvent("main", "@"));

        _input.SetImeState("main", null);
        Assert.False((bool)_node.Page("""return fire(canvas, "keydown", { code: "KeyB", key: "b" }).defaultPrevented""")!);
        AssertInput(new KeyInputEvent("main", KeyPhase.Down, "KeyB", "b"));
    }

    [Fact]
    public void LosingTheWindowReleasesWhatIsHeldFirst()
    {
        _node.Page("""
            fire(canvas, "keydown", { code: "KeyW", key: "w" });
            fire(canvas, "pointerdown", { pointerId: 1, clientX: 60, clientY: 45, button: 0, buttons: 1 });
            fire(window, "blur");
            fire(window, "focus");
            document.hidden = true;
            fire(document, "visibilitychange");
            document.hidden = false;
            fire(document, "visibilitychange");
            """);
        AssertInput(
            new KeyInputEvent("main", KeyPhase.Down, "KeyW", "w"),
            new PointerInputEvent("main", PointerPhase.Down, 1, 100, 50, 0, 1),
            new KeyInputEvent("main", KeyPhase.Up, "KeyW", "w"),
            new PointerInputEvent("main", PointerPhase.Cancel, 1, 100, 50, 0, 0),
            new FocusInputEvent("main", false),
            new FocusInputEvent("main", true),
            new FocusInputEvent("main", false, Background: true),
            new FocusInputEvent("main", true));
    }

    [Fact]
    public void AWindowWithoutTheFocusSaysSoFromTheStart()
    {
        _node.Page("document.focused = false");
        _input.AttachWindow("main", "#icicle-canvas");
        AssertInput(new FocusInputEvent("main", false));
        _node.Page("""fire(window, "focus")""");
        AssertInput(new FocusInputEvent("main", true));
    }

    [Fact]
    public void AGamepadArrivesChangesAndLeaves()
    {
        GamepadInputEvent AfterAFrame(string change)
        {
            _node.Page(change + "\nframe();");
            return Assert.IsType<GamepadInputEvent>(Assert.Single(_input.Drain()));
        }
        var pad = AfterAFrame("""
            pads.push({ index: 2, connected: true, axes: [0.5, 0, 0, -1], buttons: Array.from({ length: 17 }, () => ({ pressed: false, value: 0 })) });
            pads[0].buttons[0].pressed = true;
            pads[0].buttons[7].value = 0.25;
            fire(window, "gamepadconnected");
            """);
        Assert.Equal((2, true, GamepadButton.A), (pad.GamepadId, pad.Connected, pad.Buttons));
        Assert.Equal([0.5f, 0f, 0f, -1f, 0f, 0.25f], pad.Axes);

        pad = AfterAFrame("pads[0].buttons[0].pressed = false; pads[0].buttons[12].pressed = true;");
        Assert.Equal((2, true, GamepadButton.DpadUp), (pad.GamepadId, pad.Connected, pad.Buttons));
        _node.Page("frame();");
        Assert.Empty(_input.Drain());

        pad = AfterAFrame("""pads.length = 0; fire(window, "gamepaddisconnected");""");
        Assert.Equal((2, false, GamepadButton.None), (pad.GamepadId, pad.Connected, pad.Buttons));
    }

    [Fact]
    public void TheGameSetsTheCursorAndLocksThePointer()
    {
        _input.SetCursor("main", "text");
        Assert.Equal("text", PageText("return canvas.style.cursor"));

        _node.Page("""fire(canvas, "pointermove", { pointerId: 1, clientX: 60, clientY: 45, button: -1, buttons: 0 });""");
        _input.SetPointerLock("main", true);
        _node.Page("""
            if (document.pointerLockElement !== canvas) throw new Error("The pointer is not locked.");
            fire(canvas, "pointermove", { pointerId: 1, clientX: 60, clientY: 45, movementX: 3, movementY: -4, button: -1, buttons: 0 });
            """);
        AssertInput(
            new PointerInputEvent("main", PointerPhase.Move, 1, 100, 50, -1, 0),
            new PointerInputEvent("main", PointerPhase.Move, 1, 100, 50, -1, 0, InputModifier.None, 6, -8));

        _input.SetPointerLock("main", false);
        Assert.Null(_node.Page("return document.pointerLockElement"));
    }

    [Fact]
    public async Task ThePasteOfAKeyPressComesBeforeTheClipboardAndAFailedReadIsAnError()
    {
        _node.Page("""
            clipboard.text = "from the clipboard";
            const paste = { clipboardData: { getData: () => "from the key press" } };
            if (fire(canvas, "paste", paste).defaultPrevented) throw new Error("Only the paste of Ctrl+V belongs to the game.");
            fire(canvas, "keydown", { code: "KeyV", key: "v", ctrlKey: true });
            if (!fire(canvas, "paste", paste).defaultPrevented) throw new Error("The browser pastes too.");
            """);
        Assert.Equal("from the key press", await _input.ReadClipboardAsync());
        Assert.Equal("from the clipboard", await _input.ReadClipboardAsync());

        _node.Page("""
            fire(canvas, "keydown", { code: "KeyV", key: "v", ctrlKey: true });
            fire(canvas, "paste", { clipboardData: { getData: () => "older than the copy" } });
            """);
        await _input.WriteClipboardAsync("copied");
        Assert.Equal("copied", PageText("return clipboard.text"));
        Assert.Equal("copied", await _input.ReadClipboardAsync());

        _node.Page("clipboard.failure = 'Read permission denied.'");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _input.ReadClipboardAsync());
        Assert.Contains("Read permission denied.", error.Message);
    }

    [Fact]
    public void TheCanvasFollowsItsPlaceOnThePageAndInputFollowsTheCanvas()
    {
        Assert.Equal((800u, 600u, 400d, 2f), (_shown.Width, _shown.Height, _shown.ShownWidth, _shown.ScaleFactor));

        _node.Page("show(200, 100)");
        var metrics = _bridge.CanvasGetMetrics("main");
        Assert.Equal((400u, 200u, 200d, 2f), (metrics.Width, metrics.Height, metrics.ShownWidth, metrics.ScaleFactor));

        _bridge.CanvasSetSize("main", 1000, 1000);
        _node.Page("devicePixelRatio = 5; fire(window, 'resize');");
        metrics = _bridge.CanvasGetMetrics("main");
        Assert.Equal((1000u, 500u, 5f, 5d), (metrics.Width, metrics.Height, metrics.ScaleFactor, metrics.DevicePixelRatio));
        _node.Page("""fire(canvas, "wheel", { clientX: 60, clientY: 45, deltaX: 0, deltaY: 0, deltaMode: 0 });""");
        AssertInput(new WheelInputEvent("main", 250, 125, 0, 0));
    }

    [Fact]
    public void SavesAreKeptByThePageAndAFullStorageIsAnError()
    {
        _node.Call("storageSet", "slot/1", "one");
        Assert.Equal("one", (string?)_node.Call("storageGet", "slot/1"));
        Assert.Equal("one", PageText("return localStorage.getItem('icicle.save:slot/1')"));
        Assert.False((bool)_node.Call("storageTryReplace", "slot/1", "other", "two", null)!);
        Assert.True((bool)_node.Call("storageTryReplace", "slot/1", "one", "two", "slot/1.bak")!);
        Assert.Equal("""["slot/1","slot/1.bak"]""", (string?)_node.Call("storageKeys", "slot/"));
        _node.Call("storageRemove", "slot/1.bak");
        Assert.Null(_node.Call("storageGet", "slot/1.bak"));

        _node.Page("localStorage.full = true");
        var error = Assert.Throws<InvalidOperationException>(() => _node.Call("storageSet", "slot/2", "x"));
        Assert.Contains("QuotaExceededError: The quota has been exceeded.", error.Message);
    }

    [Fact]
    public void AStepThatFailsIsShownOnThePage()
    {
        _node.Call("reportFailure", "ICICLE-STEP-7");
        Assert.Equal(["ICICLE-STEP-7"], _node.Page("return failures")!.AsArray().Select(static code => (string?)code));
    }

    [Fact]
    public void ThePageHearsThatTheGameHasStarted()
    {
        Assert.Empty(_node.Page("return started")!.AsArray());
        _node.Call("reportStarted");
        Assert.Single(_node.Page("return started")!.AsArray());
    }

    [Fact]
    public void ADetachedWindowIsLeftAlone()
    {
        _input.DetachWindow("main");
        _node.Page("""fire(canvas, "keydown", { code: "KeyW", key: "w" });""");
        Assert.Empty(_input.Drain());
        Assert.Throws<InvalidOperationException>(() => _input.AttachWindow("other", "#no-such-canvas"));
    }
}

public sealed class BrowserPageTests() : BrowserPageContractTests(threaded: false);

public sealed class ThreadedBrowserPageTests() : BrowserPageContractTests(threaded: true)
{
    [Fact]
    public void AWorkerThatDiesIsAFailureOfTheGame()
    {
        _node.Page("worker.fail()");
        Assert.Equal(["ICICLE-START"], _node.Page("return failures")!.AsArray().Select(static code => (string?)code));
    }

    [Fact]
    public void AGameInAWorkerHasOneCanvasAndSaysSo()
    {
        var error = Assert.Throws<InvalidOperationException>(() => _bridge.CanvasAttach("other", "#icicle-canvas", syncDpr: true));
        Assert.Contains("one canvas, that of window \"main\"", error.Message);
    }

    [Theory]
    [InlineData("crossOriginIsolated = false", "#icicle-canvas", "Cross-Origin-Opener-Policy")]
    [InlineData("canvas.transferControlToOffscreen = undefined", "#icicle-canvas", "OffscreenCanvas")]
    [InlineData("", "#other", "\"#other\" was not found")]
    public void APageThatCannotGiveItsCanvasAwaySaysWhy(string change, string selector, string expected)
    {
        using var node = new NodeBridge();
        var error = Assert.Throws<InvalidOperationException>(() => node.Page($"{change};\njs.giveCanvasToWorker('{selector}', null, 'dotnet.js')"));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void AThreadThatStartsOnAWorkerWhichStillLoadsIsHeardWhenItHas()
    {
        using var node = new NodeBridge();
        var heard = node.Page("""
            const heard = [];
            let loads;
            class Worker { postMessage(...message) { heard.push(message); } }
            const threads = { loadWasmModuleToWorker(worker) { worker.postMessage("load"); return new Promise((done) => { loads = done; }); } };
            js.holdThreadStarts(threads);
            const worker = new Worker();
            const loaded = threads.loadWasmModuleToWorker(worker);
            worker.postMessage("run", ["port"]);
            worker.postMessage("check");
            const before = [...heard];
            loads(worker);
            await loaded;
            worker.postMessage("check again");
            return [before, heard];
            """);
        Assert.Equal("""[[["load"]],[["load"],["run",["port"]],["check"],["check again"]]]""", heard!.ToJsonString());
    }
}

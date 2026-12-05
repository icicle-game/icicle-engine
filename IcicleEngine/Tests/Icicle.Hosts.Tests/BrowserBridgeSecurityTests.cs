using System.Diagnostics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Host.Browser;

namespace Icicle.Hosts.Tests;

public sealed class BrowserBridgeSecurityTests
{
    [Fact]
    public async Task RelayClientPinnedReadOnlyCannotBeDowngradedByFrame()
    {
        var bridge = new RelayStubBridge();
        using var pinned = new BrowserRelayClient(bridge, readOnly: true);
        Assert.True(pinned.IsReadOnly);

        var observed = new List<bool>();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pinned.RpcRequested += req =>
        {
            observed.Add(req.ReadOnly);
            if (observed.Count == 3) tcs.TrySetResult();
            return Task.FromResult<string?>("{}");
        };
        pinned.Connect("ws://127.0.0.1:4173");

        bridge.Deliver("""{"type":"custom","event":"icicle:rpc","data":{"id":1,"readOnly":false,"message":"{}"}}""");
        bridge.Deliver("""{"type":"custom","event":"icicle:rpc","data":{"id":2,"message":"{}"}}""");
        bridge.Deliver("""{"type":"custom","event":"icicle:rpc","data":{"id":3,"readOnly":true,"message":"{}"}}""");
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([true, true, true], observed);

        using var writable = new BrowserRelayClient(bridge);
        Assert.False(writable.IsReadOnly);
        var writableObserved = new List<bool>();
        var tcs2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        writable.RpcRequested += req =>
        {
            writableObserved.Add(req.ReadOnly);
            if (writableObserved.Count == 2) tcs2.TrySetResult();
            return Task.FromResult<string?>("{}");
        };
        writable.Connect("ws://127.0.0.1:4173");
        bridge.Deliver("""{"type":"custom","event":"icicle:rpc","data":{"id":4,"readOnly":false,"message":"{}"}}""");
        bridge.Deliver("""{"type":"custom","event":"icicle:rpc","data":{"id":5,"readOnly":true,"message":"{}"}}""");
        await tcs2.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([false, true], writableObserved);
    }

    [Fact]
    public async Task BrowserAppHostPinnedReadOnlyRejectsMutatingRelayAndDirectRpc()
    {
        var factoryCalls = 0;
        var bridge = new RelayStubBridge();
        await using var hostPinned = new BrowserAppHost(
            bridge,
            defaultAppFactory: (_, _, _, _) =>
            {
                factoryCalls++;
                throw new InvalidOperationException("Factory must not run in read-only mode.");
            },
            readOnly: true);

        Assert.True(hostPinned.IsReadOnly);

        // Even an externally attached writable relay client cannot downgrade a read-only BrowserAppHost.
        using var externalRelay = new BrowserRelayClient(bridge, readOnly: false);
        hostPinned.AttachRelay(externalRelay);
        externalRelay.Connect("ws://127.0.0.1:4173");

        var sentBefore = bridge.Sent.Count;
        bridge.Deliver("""{"type":"custom","event":"icicle:rpc","data":{"id":10,"readOnly":false,"message":"{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"host.create_app\",\"params\":{\"appId\":\"x\",\"mode\":\"play\"}}"}}""");
        var reply = await WaitForReplyAsync(bridge, sentBefore, 10);
        var inner = JsonNode.Parse(reply["data"]!["response"]!.GetValue<string>())!;
        Assert.NotNull(inner["error"]);
        Assert.Equal(0, factoryCalls);

        // Read-only method still works.
        sentBefore = bridge.Sent.Count;
        bridge.Deliver("""{"type":"custom","event":"icicle:rpc","data":{"id":11,"readOnly":false,"message":"{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"host.apps\",\"params\":{}}"}}""");
        var appsReply = await WaitForReplyAsync(bridge, sentBefore, 11);
        var appsInner = JsonNode.Parse(appsReply["data"]!["response"]!.GetValue<string>())!;
        Assert.Null(appsInner["error"]);

        // Direct Connect(ReadOnly: false) on a read-only host stays read-only.
        var send = hostPinned.Connect(options: new BrowserConnectOptions(ReadOnly: false));
        var directReply = JsonNode.Parse((await send("""{"jsonrpc":"2.0","id":3,"method":"host.create_app","params":{"appId":"y","mode":"play"}}"""))!)!;
        Assert.NotNull(directReply["error"]);
        Assert.Equal(0, factoryCalls);

        // A writable host with ConnectRelay(..., readOnly: true) also pins the relay to read-only.
        var bridge2 = new RelayStubBridge();
        await using var relayPinnedHost = new BrowserAppHost(
            bridge2,
            defaultAppFactory: (_, _, _, _) =>
            {
                factoryCalls++;
                throw new InvalidOperationException("Factory must not run on a read-only relay.");
            });
        var roRelay = relayPinnedHost.ConnectRelay("ws://127.0.0.1:4173", readOnly: true);
        Assert.True(roRelay.IsReadOnly);
        sentBefore = bridge2.Sent.Count;
        bridge2.Deliver("""{"type":"custom","event":"icicle:rpc","data":{"id":12,"readOnly":false,"message":"{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"host.create_app\",\"params\":{\"appId\":\"z\",\"mode\":\"play\"}}"}}""");
        var roReply = await WaitForReplyAsync(bridge2, sentBefore, 12);
        var roInner = JsonNode.Parse(roReply["data"]!["response"]!.GetValue<string>())!;
        Assert.NotNull(roInner["error"]);
        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public async Task BrowserJsBridgeEnforcesSecurityGuards()
    {
        var jsPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "icicle-browser.js");
        Assert.True(File.Exists(jsPath), $"Expected icicle-browser.js at {jsPath}");

        var nodeScript = """
            import assert from "node:assert/strict";
            import { pathToFileURL } from "node:url";

            const mod = await import(pathToFileURL(process.env.ICICLE_BROWSER_JS).href);

            // 1. gpuReplayCommands: reject negative slen (infinite loop) and OOB slen.
            {
              const makeSetLabel = (slen, extra = 0) => {
                const buf = new Uint8Array(9 + extra);
                const dv = new DataView(buf.buffer);
                buf[0] = 32; // SetLabel
                dv.setInt32(1, 0, true);
                dv.setInt32(5, slen, true);
                return buf;
              };
              assert.throws(() => mod.gpuReplayCommands(makeSetLabel(-9)), RangeError);
              assert.throws(() => mod.gpuReplayCommands(makeSetLabel(64)), RangeError);
              // Valid slen = 0 and slen = 3 pass cleanly (no-op on handle 0).
              mod.gpuReplayCommands(makeSetLabel(0));
              mod.gpuReplayCommands(makeSetLabel(3, 3));
            }

            // 2. attachWorkerCanvasHost: enforce origin in window context and allow "" only in WorkerGlobalScope.
            {
              const listeners = new Map();
              globalThis.addEventListener = (type, fn) => listeners.set(type, fn);
              globalThis.removeEventListener = (type, fn) => { if (listeners.get(type) === fn) listeners.delete(type); };

              const canvas = { width: 10, height: 10 };
              mod.registerOffscreenCanvas("main", canvas);

              globalThis.window = globalThis;
              globalThis.location = { origin: "https://app.example", href: "https://app.example/index.html" };
              const detachWin = mod.attachWorkerCanvasHost("main");
              const dispatch = (origin, width) => listeners.get("message")({
                origin,
                data: { type: "icicle:offscreen-canvas", windowId: "main", resize: true, width, height: 20 },
              });

              dispatch("https://evil.example", 99);
              assert.equal(canvas.width, 10, "cross-origin window message must be rejected");
              dispatch("", 88);
              assert.equal(canvas.width, 10, "empty-origin window message must be rejected");
              dispatch("https://app.example", 77);
              assert.equal(canvas.width, 77, "same-origin window message must be accepted");

              globalThis.location = { origin: "null", href: "file:///index.html" };
              dispatch("null", 66);
              assert.equal(canvas.width, 77, "opaque null origin must be rejected");
              detachWin();

              delete globalThis.window;
              class FakeWorkerGlobalScope {
                constructor() { this.location = { origin: "https://app.example", href: "https://app.example/worker.js" }; }
              }
              globalThis.WorkerGlobalScope = FakeWorkerGlobalScope;
              globalThis.self = new FakeWorkerGlobalScope();
              const detachWorker = mod.attachWorkerCanvasHost("main");
              dispatch("https://evil.example", 55);
              assert.equal(canvas.width, 77, "cross-origin worker message must be rejected");
              dispatch("", 44);
              assert.equal(canvas.width, 44, "empty-origin message inside WorkerGlobalScope must be accepted");
              detachWorker();
              delete globalThis.self;
              delete globalThis.WorkerGlobalScope;
              mod.unregisterOffscreenCanvas("main");
            }

            // 3. relayConnect: require ws:/wss: protocol and cap inbound messages at 16 MiB UTF-8.
            {
              const sockets = [];
              class FakeWebSocket {
                static OPEN = 1;
                constructor(url) {
                  this.url = url;
                  this.readyState = 1;
                  this.closed = false;
                  this.handlers = new Map();
                  sockets.push(this);
                }
                addEventListener(type, fn) { this.handlers.set(type, fn); }
                emit(type, ev) { this.handlers.get(type)?.(ev); }
                send() {}
                close() { this.closed = true; }
              }
              globalThis.WebSocket = FakeWebSocket;
              globalThis.location = { origin: "https://app.example", href: "https://app.example/index.html" };

              for (const bad of [
                "http://127.0.0.1:4173",
                "https://evil.example/relay",
                "javascript:alert(1)",
                "file:///etc/passwd",
                "data:text/plain,hi",
              ]) {
                assert.throws(() => mod.relayConnect(bad, () => {}, () => {}), `expected ${bad} rejected`);
              }

              const received = [];
              const states = [];
              const id1 = mod.relayConnect("ws://127.0.0.1:4173/relay", (m) => received.push(m), (s) => states.push(s));
              const ws1 = sockets.at(-1);
              ws1.emit("message", { data: "ok" });
              assert.deepEqual(received, ["ok"]);
              ws1.emit("message", { data: "a".repeat(16 * 1024 * 1024 + 1) });
              assert.deepEqual(received, ["ok"], "oversize ASCII frame must be dropped");
              assert.equal(ws1.closed, true, "oversize ASCII frame must close relay socket");
              assert.ok(states.includes("error"));
              mod.relayClose(id1);

              const received2 = [];
              const states2 = [];
              const id2 = mod.relayConnect("wss://app.example/relay", (m) => received2.push(m), (s) => states2.push(s));
              const ws2 = sockets.at(-1);
              ws2.emit("message", { data: "\u4e2d".repeat(6 * 1024 * 1024) }); // 18 MiB UTF-8
              assert.deepEqual(received2, [], "oversize multi-byte UTF-8 frame must be dropped");
              assert.equal(ws2.closed, true, "oversize multi-byte UTF-8 frame must close relay socket");
              assert.ok(states2.includes("error"));
              mod.relayClose(id2);
            }

            // 4. fetchBegin: allow relative/same-origin URLs and reject cross-origin/non-http(s).
            {
              const fetched = [];
              globalThis.fetch = async (url) => {
                fetched.push(String(url));
                return {
                  ok: true,
                  status: 200,
                  statusText: "OK",
                  headers: { get: () => "application/octet-stream" },
                  arrayBuffer: async () => new Uint8Array([1, 2]).buffer,
                };
              };
              globalThis.location = { origin: "https://app.example", href: "https://app.example/game/index.html" };
              const r1 = JSON.parse(await mod.fetchBegin("./content/manifest.json", false));
              assert.equal(r1.status, 200);
              mod.fetchTakeBytes(r1.token);
              const r2 = JSON.parse(await mod.fetchBegin("https://app.example/game/a.bin", true));
              assert.equal(r2.status, 200);
              mod.fetchTakeBytes(r2.token);
              assert.equal(fetched.length, 2);

              for (const bad of [
                "https://evil.example/a.bin",
                "//evil.example/a.bin",
                "data:text/plain,hi",
                "file:///etc/passwd",
              ]) {
                await assert.rejects(() => mod.fetchBegin(bad, false), `expected ${bad} rejected`);
              }
              assert.equal(fetched.length, 2, "rejected URLs must not invoke fetch()");

              delete globalThis.location;
              const r3 = JSON.parse(await mod.fetchBegin("./content/rel.bin", false));
              assert.equal(r3.status, 200);
              mod.fetchTakeBytes(r3.token);
              await assert.rejects(() => mod.fetchBegin("https://evil.example/a.bin", false));
              await assert.rejects(() => mod.fetchBegin("//evil.example/a.bin", false));
            }

            // 5 & 6. ensureTextScratch (via textAnalyzeCodepoints) & textRasterize bounds via tiny mock WASM module.
            {
              const uleb = (n) => {
                const out = [];
                do {
                  let b = n & 0x7f;
                  n >>>= 7;
                  if (n !== 0) b |= 0x80;
                  out.push(b);
                } while (n !== 0);
                return out;
              };
              const str = (s) => {
                const b = [...new TextEncoder().encode(s)];
                return [...uleb(b.length), ...b];
              };
              const sec = (id, payload) => [id, ...uleb(payload.length), ...payload];
              const body = (code) => [...uleb(code.length + 2), 0x00, ...code, 0x0b];
              const i32 = 0x7f;
              const types = [
                [0x60, 0, 1, i32],                                        // 0: () -> i32 (itx_version)
                [0x60, 1, i32, 1, i32],                                   // 1: (i32) -> i32 (itx_alloc)
                [0x60, 1, i32, 0],                                        // 2: (i32) -> () (itx_free)
                [0x60, 4, i32, i32, i32, i32, 1, i32],                    // 3: (i32,i32,i32,i32) -> i32 (itx_raster)
                [0x60, 6, i32, i32, i32, i32, i32, i32, 1, i32],          // 4: (6*i32) -> i32 (itx_analyze_codepoints)
              ];
              // memory layout: [0..3]="\0" version, [4..7]=allocCount, [16..31]=raster header (w,h,l,t)
              const wasm = new Uint8Array([
                0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00,
                ...sec(1, [...uleb(types.length), ...types.flat()]),
                ...sec(3, [5, 0, 1, 2, 3, 4]),
                ...sec(5, [1, 0x00, 1]), // 1 page = 65536 bytes
                ...sec(7, [
                  6,
                  ...str("memory"), 0x02, 0,
                  ...str("itx_version"), 0x00, 0,
                  ...str("itx_alloc"), 0x00, 1,
                  ...str("itx_free"), 0x00, 2,
                  ...str("itx_raster"), 0x00, 3,
                  ...str("itx_analyze_codepoints"), 0x00, 4,
                ]),
                ...sec(10, [
                  5,
                  // itx_version(): return 0
                  ...body([0x41, 0x00]),
                  // itx_alloc(cap): mem[4] += 1; return 64 (0x40) — returns small ptr if called!
                  ...body([
                    0x41, 0x04,
                    0x41, 0x04, 0x28, 0x02, 0x00,
                    0x41, 0x01, 0x6a,
                    0x36, 0x02, 0x00,
                    0x41, 0xc0, 0x00,
                  ]),
                  // itx_free(ptr): noop
                  ...body([]),
                  // itx_raster(inst, w, h, bin): if (inst == 99) return mem[4] else mem[16]=w; mem[20]=h; return 16
                  ...body([
                    0x41, 0x10, 0x20, 0x01, 0x36, 0x02, 0x00,
                    0x41, 0x14, 0x20, 0x02, 0x36, 0x02, 0x00,
                    0x41, 0x18, 0x41, 0x04, 0x28, 0x02, 0x00, 0x36, 0x02, 0x00,
                    0x41, 0x10,
                  ]),
                  // itx_analyze_codepoints(...): return 0
                  ...body([0x41, 0x00]),
                ]),
              ]);

              await mod.textInitBytes(wasm);
              const readAllocCount = () => {
                const ok = mod.textRasterize(0, 0, 0, 0);
                assert.equal(ok.byteLength, 16);
                return new DataView(ok.buffer, ok.byteOffset, 16).getInt32(8, true);
              };

              // textRasterize valid + malicious dimensions.
              assert.equal(mod.textRasterize(0, 2, 3, 0).byteLength, 22);
              assert.equal(mod.textRasterize(0, -1, 4, 0).byteLength, 0, "negative width must return empty");
              assert.equal(mod.textRasterize(0, 4, -1, 0).byteLength, 0, "negative height must return empty");
              assert.equal(mod.textRasterize(0, -1, -4, 0).byteLength, 0, "double negative dims must return empty");
              assert.equal(mod.textRasterize(0, 0x10000, 0x10000, 0).byteLength, 0, "overflowing area must return empty");
              assert.equal(mod.textRasterize(0, 512, 512, 0).byteLength, 0, "OOB area must return empty");

              // ensureTextScratch must reject needed > 0x7fff_ffff without calling itx_alloc (no ToUint32 wrap).
              const empty = new Uint8Array(0);
              const before = readAllocCount();
              const rc1 = mod.textAnalyzeCodepoints(
                { _unsafe_create_view: () => ({ byteLength: 0x8000_0000 }) },
                empty,
                empty,
                empty,
              );
              assert.equal(rc1, -1, "needed = 0x8000_0000 must fail");
              assert.equal(readAllocCount(), before, "itx_alloc must not be called when needed > 0x7fff_ffff");

              const rc2 = mod.textAnalyzeCodepoints(
                { _unsafe_create_view: () => ({ byteLength: 0x40004 }) },
                { _unsafe_create_view: () => ({ byteLength: 0x40000 }) },
                empty,
                { _unsafe_create_view: () => ({ byteLength: 0x1_0001_0000 }) },
              );
              assert.equal(rc2, -1, "covBytesLen > 2^32 must fail instead of wrapping via ToUint32");
              assert.equal(readAllocCount(), before, "itx_alloc must not be called on overflowing cpCount * instCount");
            }
            """;

        var psi = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("--input-type=module");
        psi.Environment["ICICLE_BROWSER_JS"] = jsPath;

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return; // Skip only when node is unavailable on the host.
        }
        Assert.NotNull(proc);
        using (proc)
        {
            await proc!.StandardInput.WriteAsync(nodeScript);
            proc.StandardInput.Close();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                Assert.Fail("Node JS security check timed out (possible infinite loop in gpuReplayCommands).");
            }
            var stderr = await proc.StandardError.ReadToEndAsync();
            var stdout = await proc.StandardOutput.ReadToEndAsync();
            Assert.True(proc.ExitCode == 0, $"node exited {proc.ExitCode}.\nstdout:\n{stdout}\nstderr:\n{stderr}");
        }
    }

    private static async Task<JsonNode> WaitForReplyAsync(RelayStubBridge bridge, int startIndex, long id)
    {
        for (var i = 0; i < 200; i++)
        {
            string[] snapshot;
            lock (bridge.Sent) snapshot = bridge.Sent.ToArray();
            for (var j = startIndex; j < snapshot.Length; j++)
            {
                var node = JsonNode.Parse(snapshot[j]);
                if (node?["event"]?.GetValue<string>() == "icicle:rpc" &&
                    node["data"]?["id"]?.GetValue<long>() == id)
                {
                    return node;
                }
            }
            await Task.Delay(5);
        }
        throw new TimeoutException($"Timed out waiting for Relay RPC reply id={id}.");
    }

    private sealed class RelayStubBridge : IBrowserBridge
    {
        private Action<string>? _onMessage;
        private int _nextId = 1;
        public List<string> Sent { get; } = [];

        public void Deliver(string json) => _onMessage?.Invoke(json);

        public int RelayConnect(string url, Action<string> onMessage, Action<string> onState)
        {
            _onMessage = onMessage;
            return _nextId++;
        }

        public bool RelaySend(int relayId, string json)
        {
            lock (Sent) Sent.Add(json);
            return true;
        }

        public void RelayClose(int relayId) => _onMessage = null;

        public BrowserEnvironmentInfo GetEnvironmentInfo() => throw new NotSupportedException();
        public double PerfNow() => throw new NotSupportedException();
        public int RequestAnimationFrame(Action<double> callback) => throw new NotSupportedException();
        public void CancelAnimationFrame(int token) => throw new NotSupportedException();
        public Task<byte[]> EncodePngAsync(int width, int height, byte[] rgbaBytes) => throw new NotSupportedException();
        public bool GpuHasNavigator() => throw new NotSupportedException();
        public string GpuGetPreferredCanvasFormat() => throw new NotSupportedException();
        public Task<string> GpuRequestAdapterAsync(bool forceFallback, string powerPreference) => throw new NotSupportedException();
        public Task<string> GpuAdapterRequestDeviceAsync(int adapterHandle, string descriptorJson) => throw new NotSupportedException();
        public Task<string> GpuDeviceAwaitLostAsync(int deviceHandle) => throw new NotSupportedException();
        public string GpuDeviceDrainErrors(int deviceHandle) => throw new NotSupportedException();
        public void GpuDevicePushErrorScope(int deviceHandle, string filter) => throw new NotSupportedException();
        public Task<string> GpuDevicePopErrorScopeAsync(int deviceHandle) => throw new NotSupportedException();
        public void GpuDeviceDestroy(int deviceHandle) => throw new NotSupportedException();
        public void GpuSetLabel(int handle, string label) => throw new NotSupportedException();
        public void GpuRelease(int handle) => throw new NotSupportedException();
        public int GpuDeviceCreateBuffer(int deviceHandle, double size, double usage, bool mappedAtCreation, string label) => throw new NotSupportedException();
        public Task GpuBufferMapAsync(int bufferHandle, double mode, double offset, double size) => throw new NotSupportedException();
        public byte[] GpuBufferReadMappedRange(int bufferHandle, double offset, double size) => throw new NotSupportedException();
        public void GpuBufferWriteMappedRange(int bufferHandle, double offset, ReadOnlySpan<byte> data) => throw new NotSupportedException();
        public void GpuBufferUnmap(int bufferHandle) => throw new NotSupportedException();
        public void GpuBufferDestroy(int bufferHandle) => throw new NotSupportedException();
        public int GpuDeviceCreateTexture(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuTextureCreateView(int textureHandle, string descriptorJson) => throw new NotSupportedException();
        public void GpuTextureDestroy(int textureHandle) => throw new NotSupportedException();
        public int GpuDeviceCreateSampler(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuDeviceCreateBindGroupLayout(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuDeviceCreatePipelineLayout(int deviceHandle, int[] layoutHandles, string label) => throw new NotSupportedException();
        public int GpuDeviceCreateBindGroup(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuDeviceCreateShaderModule(int deviceHandle, string code, string label) => throw new NotSupportedException();
        public Task<string> GpuShaderGetCompilationInfoAsync(int moduleHandle) => throw new NotSupportedException();
        public int GpuDeviceCreateComputePipeline(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public Task<int> GpuDeviceCreateComputePipelineAsync(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuDeviceCreateRenderPipeline(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public Task<int> GpuDeviceCreateRenderPipelineAsync(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuPipelineGetBindGroupLayout(int pipelineHandle, int index) => throw new NotSupportedException();
        public int GpuDeviceCreateQuerySet(int deviceHandle, string type, int count, string label) => throw new NotSupportedException();
        public void GpuQuerySetDestroy(int querySetHandle) => throw new NotSupportedException();
        public int GpuDeviceCreateRenderBundleEncoder(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuRbeFinish(int rbeHandle, string label) => throw new NotSupportedException();
        public int GpuDeviceCreateCommandEncoder(int deviceHandle, string label) => throw new NotSupportedException();
        public int GpuEncoderBeginRenderPass(int encoderHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuEncoderBeginComputePass(int encoderHandle, string descriptorJson) => throw new NotSupportedException();
        public void GpuEncoderCopyBufferToBuffer(int encoderHandle, int src, double srcOffset, int dst, double dstOffset, double size) => throw new NotSupportedException();
        public void GpuEncoderCopyBufferToTexture(int encoderHandle, string descriptorJson) => throw new NotSupportedException();
        public void GpuEncoderCopyTextureToBuffer(int encoderHandle, string descriptorJson) => throw new NotSupportedException();
        public void GpuEncoderCopyTextureToTexture(int encoderHandle, string descriptorJson) => throw new NotSupportedException();
        public void GpuEncoderClearBuffer(int encoderHandle, int bufferHandle, double offset, double size) => throw new NotSupportedException();
        public void GpuEncoderResolveQuerySet(int encoderHandle, int querySetHandle, int firstQuery, int queryCount, int destination, double destinationOffset) => throw new NotSupportedException();
        public void GpuEncoderPushDebugGroup(int encoderHandle, string label) => throw new NotSupportedException();
        public void GpuEncoderPopDebugGroup(int encoderHandle) => throw new NotSupportedException();
        public void GpuEncoderInsertDebugMarker(int encoderHandle, string label) => throw new NotSupportedException();
        public int GpuEncoderFinish(int encoderHandle, string label) => throw new NotSupportedException();
        public void GpuPassSetPipeline(int passHandle, int pipelineHandle) => throw new NotSupportedException();
        public void GpuPassSetBindGroup(int passHandle, int index, int bindGroupHandle, ReadOnlySpan<uint> dynamicOffsets) => throw new NotSupportedException();
        public void GpuPassSetVertexBuffer(int passHandle, int slot, int bufferHandle, double offset, double size) => throw new NotSupportedException();
        public void GpuPassSetIndexBuffer(int passHandle, int bufferHandle, string format, double offset, double size) => throw new NotSupportedException();
        public void GpuRpSetViewport(int passHandle, float x, float y, float width, float height, float minDepth, float maxDepth) => throw new NotSupportedException();
        public void GpuRpSetScissorRect(int passHandle, int x, int y, int width, int height) => throw new NotSupportedException();
        public void GpuRpSetBlendConstant(int passHandle, double r, double g, double b, double a) => throw new NotSupportedException();
        public void GpuRpSetStencilReference(int passHandle, int reference) => throw new NotSupportedException();
        public void GpuPassDraw(int passHandle, int vertexCount, int instanceCount, int firstVertex, int firstInstance) => throw new NotSupportedException();
        public void GpuPassDrawIndexed(int passHandle, int indexCount, int instanceCount, int firstIndex, int baseVertex, int firstInstance) => throw new NotSupportedException();
        public void GpuRpDrawIndirect(int passHandle, int bufferHandle, double offset) => throw new NotSupportedException();
        public void GpuRpDrawIndexedIndirect(int passHandle, int bufferHandle, double offset) => throw new NotSupportedException();
        public void GpuRpMultiDrawIndirect(int passHandle, int bufferHandle, double offset, int maxCount, int countBufferHandle, double countOffset) => throw new NotSupportedException();
        public void GpuRpMultiDrawIndexedIndirect(int passHandle, int bufferHandle, double offset, int maxCount, int countBufferHandle, double countOffset) => throw new NotSupportedException();
        public void GpuRpExecuteBundles(int passHandle, int[] bundleHandles) => throw new NotSupportedException();
        public void GpuRpBeginOcclusionQuery(int passHandle, int queryIndex) => throw new NotSupportedException();
        public void GpuRpEndOcclusionQuery(int passHandle) => throw new NotSupportedException();
        public void GpuCpDispatch(int passHandle, int x, int y, int z) => throw new NotSupportedException();
        public void GpuCpDispatchIndirect(int passHandle, int bufferHandle, double offset) => throw new NotSupportedException();
        public void GpuPassEnd(int passHandle) => throw new NotSupportedException();
        public void GpuReplayCommands(ReadOnlySpan<byte> commands) => throw new NotSupportedException();
        public void GpuQueueSubmit(int queueHandle, int[] commandBufferHandles) => throw new NotSupportedException();
        public void GpuQueueWriteBuffer(int queueHandle, int bufferHandle, double bufferOffset, ReadOnlySpan<byte> data) => throw new NotSupportedException();
        public void GpuQueueWriteTexture(int queueHandle, string descriptorJson, ReadOnlySpan<byte> data) => throw new NotSupportedException();
        public Task GpuQueueOnSubmittedWorkDoneAsync(int queueHandle) => throw new NotSupportedException();
        public BrowserCanvasMetrics CanvasAttach(string windowId, string selectorOrId, bool syncDpr) => throw new NotSupportedException();
        public BrowserCanvasMetrics CanvasGetMetrics(string windowId) => throw new NotSupportedException();
        public void CanvasSetSize(string windowId, int width, int height) => throw new NotSupportedException();
        public void CanvasDetach(string windowId) => throw new NotSupportedException();
        public void GpuCanvasConfigure(int contextHandle, string descriptorJson) => throw new NotSupportedException();
        public void GpuCanvasUnconfigure(int contextHandle) => throw new NotSupportedException();
        public string GpuCanvasGetCurrentTexture(int contextHandle) => throw new NotSupportedException();
        public void InputAttach(string windowId, string selectorOrId) => throw new NotSupportedException();
        public void InputDetach(string windowId) => throw new NotSupportedException();
        public string InputDrainJson() => throw new NotSupportedException();
        public void InputSetImeState(string windowId, bool active, float x, float y, float width, float height) => throw new NotSupportedException();
        public void InputSetCursor(string windowId, string cursor) => throw new NotSupportedException();
        public void InputSetPointerLock(string windowId, bool locked) => throw new NotSupportedException();
        public string? InputTakeRecentPaste(double maxAgeMs) => throw new NotSupportedException();
        public Task<string> ClipboardReadTextAsync() => throw new NotSupportedException();
        public Task ClipboardWriteTextAsync(string text) => throw new NotSupportedException();
        public int AudioCreate() => throw new NotSupportedException();
        public string AudioGetState(int audioId) => throw new NotSupportedException();
        public int AudioGetSampleRate(int audioId) => throw new NotSupportedException();
        public void AudioLoadClip(int audioId, int clipId, ReadOnlySpan<byte> bytes) => throw new NotSupportedException();
        public void AudioUnloadClip(int audioId, int clipId) => throw new NotSupportedException();
        public void AudioPlayVoice(int audioId, int voiceId, int clipId, float gain, float pitch, bool loop, float offset, bool spatial, float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) => throw new NotSupportedException();
        public void AudioUpdateVoice(int audioId, int voiceId, float gain, float pitch, bool loop, bool spatial, float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) => throw new NotSupportedException();
        public void AudioStopVoice(int audioId, int voiceId) => throw new NotSupportedException();
        public void AudioSetListener(int audioId, float px, float py, float pz, float fx, float fy, float fz, float ux, float uy, float uz, float gain) => throw new NotSupportedException();
        public void AudioResume(int audioId) => throw new NotSupportedException();
        public void AudioDispose(int audioId) => throw new NotSupportedException();
        public string? StorageGet(string key) => throw new NotSupportedException();
        public void StorageSet(string key, string value) => throw new NotSupportedException();
        public void StorageRemove(string key) => throw new NotSupportedException();
        public string StorageKeysJson(string prefix) => throw new NotSupportedException();
        public Task<BrowserFetchResult> FetchAsync(string url, bool noStore, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<BrowserTextInitResult> TextInitAsync(string wasmUrl) => throw new NotSupportedException();
        public Task<BrowserTextInitResult> TextInitBytesAsync(byte[] wasmBytes) => throw new NotSupportedException();
        public string TextVersion() => throw new NotSupportedException();
        public int TextLoadFace(ReadOnlySpan<byte> bytes, int index, int hinting) => throw new NotSupportedException();
        public int TextGetInstance(int face, float wght, float opsz) => throw new NotSupportedException();
        public int[] TextShape(int inst, ReadOnlySpan<char> text, string features, int script, string lang) => throw new NotSupportedException();
        public int TextGlyphFor(int inst, int codePoint) => throw new NotSupportedException();
        public int TextScriptFor(int codePoint) => throw new NotSupportedException();
        public int[] TextMetrics(int inst) => throw new NotSupportedException();
        public byte[] TextRasterize(int inst, int glyphId, int size26_6, int bin) => throw new NotSupportedException();
        public int TextProbeFace(ReadOnlySpan<byte> bytes, int index, int hinting, int testCodePoint) => throw new NotSupportedException();
        public void TextRebuild(bool replay) => throw new NotSupportedException();
    }
}

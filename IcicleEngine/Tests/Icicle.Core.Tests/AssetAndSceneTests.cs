using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class AssetAndSceneTests
{
    [Fact]
    public async Task GeneratedSubtreesParticipateInSimulationButStayOutOfSavedScenes()
    {
        await using var app = App.Create(new AppOptions([TransformPlugin.Instance]));
        await app.StartAsync();
        var world = app.World;
        var camera = world.Spawn(CoreComponents.SceneId.Init("camera"));
        string Snapshot() => SceneCodec.SaveScene(world).Scene.ToJson().ToJsonString();
        var before = Snapshot();
        var hash = WorldHasher.Compute(world).Hash;
        var generated = world.Spawn(SceneComponents.Generated.Init(),
            CoreComponents.ChildOf.Init(("parent", camera)), CoreComponents.Transform.Init());
        world.Spawn(CoreComponents.Transform.Init(), CoreComponents.ChildOf.Init(("parent", generated)));
        Assert.NotEqual(hash, WorldHasher.Compute(world).Hash);
        Assert.Equal(before, Snapshot());
        Assert.Equal(3, world.AliveEntityCount);
    }

    private sealed class InMemoryHostFiles : IHostFiles
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        public Task<byte[]> ReadAsync(string path, CancellationToken cancellationToken = default) =>
            Files.TryGetValue(path, out var bytes)
                ? Task.FromResult((byte[])bytes.Clone())
                : Task.FromException<byte[]>(new NotFoundError($"No host file \"{path}\"."));

        public Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
        {
            Files[path] = bytes.ToArray();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListAsync(string directory, CancellationToken cancellationToken = default)
        {
            var prefix = directory.Length == 0 || directory.EndsWith('/') ? directory : directory + "/";
            var list = Files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal).ToArray();
            return Task.FromResult<IReadOnlyList<string>>(list);
        }
    }

    private sealed class TestMaterial(string color, uint texHandle)
    {
        public string Color { get; } = color;
        public uint TexHandle { get; } = texHandle;
    }

    private static AssetKindDefinition MakeTextureKind() => AssetKindDefinition.DefineSync(
        "game.texture",
        static (bytes, _) => Encoding.UTF8.GetString(bytes),
        extensions: [".tex"]);

    private static AssetKindDefinition MakeMaterialKind() => AssetKindDefinition.DefineSync(
        "game.material",
        static (bytes, ctx) =>
        {
            var text = Encoding.UTF8.GetString(bytes).TrimStart();
            var obj = text.StartsWith('{')
                ? (JsonObject)JsonNode.Parse(text)!
                : TomlParser.Parse(AssetId.WithoutAssetId(text));
            var color = obj["color"]?.GetValue<string>() ?? "white";
            var texRef = obj["texture"]?.GetValue<string>();
            var handle = !string.IsNullOrEmpty(texRef) ? ctx.Load(texRef) : 0u;
            return new TestMaterial(color, handle);
        },
        extensions: [".mat"],
        inline: static (m, _) => new JsonObject { ["color"] = m.Color },
        author: static (json, _) => Encoding.UTF8.GetBytes(TomlEmitter.Emit(json as JsonObject ?? new JsonObject())));

    [Fact]
    public void AssetIdValidationRandomDerivationAndHeaderRewritingWorkCorrectly()
    {
        Assert.True(AssetId.IsValid("hac6k7xyb3"));
        Assert.False(AssetId.IsValid("0ac6k7xyb3")); // cannot start with digit
        Assert.False(AssetId.IsValid("abcdefghjk")); // must include at least one digit
        Assert.False(AssetId.IsValid("aic6k7xyb3")); // 'i' excluded from Crockford base32
        Assert.False(AssetId.IsValid("Hac6k7xyb3")); // uppercase excluded
        Assert.False(AssetId.IsValid("hac6k7xyb"));  // wrong length

        var rnd = AssetId.CreateRandom();
        Assert.True(AssetId.IsValid(rnd));

        // Deterministic derivation ignores path case and CRLF vs LF for text.
        var lf = Encoding.UTF8.GetBytes("format = \"icicle.scene@1\"\n");
        var crlf = Encoding.UTF8.GetBytes("format = \"icicle.scene@1\"\r\n");
        var id1 = AssetId.Derive("Assets/Scenes/Main.scene", lf);
        var id2 = AssetId.Derive("assets/scenes/main.scene", crlf);
        Assert.Equal(id1, id2);
        Assert.True(AssetId.IsValid(id1));

        // Header parsing & line-number-preserving removal.
        var raw = "\uFEFF# comment\n\nid = \"hac6k7xyb3\" # trailing\nformat = \"icicle.scene@1\"\n";
        Assert.Equal("hac6k7xyb3", AssetId.AssetIdOf(raw));
        var stripped = AssetId.WithoutAssetId(raw);
        Assert.Null(AssetId.AssetIdOf(stripped));
        Assert.Equal(raw.Count(c => c == '\n'), stripped.Count(c => c == '\n'));

        var inserted = AssetId.WithAssetId("format = \"icicle.scene@1\"\n", "w1a4hyxtyj");
        Assert.StartsWith("id = \"w1a4hyxtyj\"\n", inserted, StringComparison.Ordinal);

        Assert.True(AssetId.EndsInComment("\uFEFF# just comments\n  # more\n"));
        Assert.False(AssetId.EndsInComment("# comment\nformat = \"x\"\n"));
        Assert.True(AssetId.MayHoldAssetId("a/b.ts.uid", [".scene"]));
        Assert.True(AssetId.MayHoldAssetId("a/b.glb.import", [".scene"]));
        Assert.True(AssetId.MayHoldAssetId("a/b.scene", [".scene"]));
        Assert.False(AssetId.MayHoldAssetId("a/b.bin", [".scene"]));
    }

    [Fact]
    public void AnAssetIndexReadOnAnotherThreadWaitsForASetAndSeesItWhole()
    {
        const string id = "m100000001";
        var index = new AssetIndex();
        index.Set([("assets/old.material", id)]);
        Assert.Equal("assets/old.material", index.PathOf(id));
        string? read = "unread";
        var reader = new Thread(() => read = index.PathOf(id));

        // Halfway through this move the id has no path; the read starts there and must see the move whole.
        IEnumerable<(string Path, string? Id)> Move()
        {
            yield return ("assets/old.material", null);
            reader.Start();
            Assert.True(SpinWait.SpinUntil(
                () => !reader.IsAlive || (reader.ThreadState & ThreadState.WaitSleepJoin) != 0,
                TimeSpan.FromSeconds(10)));
            yield return ("assets/new.material", id);
        }

        index.Set(Move());
        reader.Join();

        Assert.Equal("assets/new.material", read);
    }

    [Fact]
    public async Task AssetIdHeaderParsingStaysLinearOnLongCrlfCommentHeaders()
    {
        var comments = string.Concat(Enumerable.Repeat("# c\r\n", 40));
        var withoutId = comments + "[x]\r\na = 1\r\n";
        var withId = comments + "id = \"hac6k7xyb3\"\r\n[x]\r\n";

        var ids = await Task.Run(() => (AssetId.AssetIdOf(withoutId), AssetId.AssetIdOf(withId)))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal((null, "hac6k7xyb3"), ids);
    }

    [Fact]
    public void AssetPathAndReferenceCanonicalizeAndRewriteInPlacePreservingComments()
    {
        Assert.Equal("assets/hero.scene#root", AssetPath.Normalize("./assets//hero.scene#root"));
        Assert.Equal("@icicle/default.mat", AssetPath.Normalize("@icicle/default.mat"));
        Assert.Throws<ArgumentOutOfRangeException>(() => AssetPath.Normalize("../escape.scene"));
        Assert.Throws<ArgumentOutOfRangeException>(() => AssetPath.Normalize("/abs.scene"));
        Assert.Throws<ArgumentOutOfRangeException>(() => AssetPath.Normalize("a\\b.scene"));
        Assert.Throws<ArgumentOutOfRangeException>(() => AssetPath.Normalize("a.scene#"));
        Assert.Throws<ArgumentOutOfRangeException>(() => AssetPath.Normalize("a.scene#x#y"));

        var (kind, path) = AssetReference.Parse("icicle.mesh:#inline/0123456789abcdef");
        Assert.Equal("icicle.mesh", kind);
        Assert.Equal("#inline/0123456789abcdef", path);
        Assert.True(AssetReference.IsAnonymous("icicle.mesh:#temp"));
        Assert.True(AssetReference.IsInline("icicle.mesh:#inline/0123456789abcdef"));

        const string toml = "# Keep me\nmesh = \"icicle.mesh:assets/a.glb#Box\"\n";
        var rewritten = AssetReference.RewriteStrings(toml, s => s == "icicle.mesh:assets/a.glb#Box" ? "icicle.mesh:hac6k7xyb3#Box" : null);
        Assert.Equal("# Keep me\nmesh = \"icicle.mesh:hac6k7xyb3#Box\"\n", rewritten);
    }

    [Fact]
    public async Task LoadsFinishingDuringDeferredReleaseArePreservedOnlyIfRequestedAgain()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var kind = AssetKindDefinition.DefineAsync<string>("game.texture", async (bytes, _) =>
        {
            await gate.Task;
            return bytes.Length == 0 ? throw new InvalidDataException("missing pixels") : Encoding.UTF8.GetString(bytes);
        });
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["ready.tex"] = "pixels",
            ["bad.tex"] = "",
            ["gone.tex"] = "unused",
        });
        await using var app = App.Create(new AppOptions(Plugins: [new PluginDefinition("game.assets", register: [kind, source])]));
        await app.StartAsync();
        var assets = app.Assets;
        var ready = assets.Load("game.texture:ready.tex");
        var bad = assets.Load("game.texture:bad.tex");
        var gone = assets.Load("game.texture:gone.tex");
        Assert.True(assets.Release("game.texture:ready.tex"));
        Assert.True(assets.Release("game.texture:bad.tex"));
        Assert.True(assets.Release("game.texture:gone.tex"));
        gate.SetResult();
        await assets.SettledAsync();
        Assert.Equal(ready, assets.Load("game.texture:ready.tex"));
        Assert.Equal(bad, assets.Load("game.texture:bad.tex"));
        app.Step(0);
        Assert.Equal("pixels", assets.GetData<string>(ready));
        Assert.Equal(AssetState.Failed, assets.GetState(bad));
        Assert.Equal(AssetState.Released, assets.GetState(gone));
        Assert.False(assets.HasPendingWork);
        Assert.Contains("game.texture:bad.tex", Assert.Single(app.Log.Read().Records, static r => r.Level == LogLevel.Error).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadingAgainDoesNotReplaceAPendingPreviewOfAReleasedAsset()
    {
        const string path = "game.material:assets/paint.mat";
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/paint.mat"] = "color = \"red\"\n",
        });
        var plugin = new PluginDefinition("game.assets", register: [MakeMaterialKind(), source]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var assets = app.Assets;
        var handle = assets.Load(path);
        await assets.SettledAsync();
        app.Step(0);
        Assert.True(assets.Release(path));
        app.Step(0);
        Assert.Equal(handle, await assets.PreviewJsonAsync(path, new JsonObject { ["color"] = "yellow" }));
        Assert.Equal(handle, assets.Load(path));
        await assets.SettledAsync();
        app.Step(0);
        Assert.Equal("yellow", assets.GetData<TestMaterial>(handle)?.Color);
    }

    [Fact]
    public async Task AReloadFailureDoesNotTurnAnExistingAssetIdIntoAMissingIdPlaceholder()
    {
        const string id = "game.material:m111111111";
        const string file = "game.material:assets/paint.mat";
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/paint.mat"] = "color = \"red\"\n",
        });
        var plugin = new PluginDefinition("game.assets", register: [MakeMaterialKind(), source]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var assets = app.Assets;
        var existing = assets.Replace(id, new TestMaterial("yellow", 0));
        app.Step(0);
        Assert.Equal("yellow", assets.GetData<TestMaterial>(existing)?.Color);
        assets.Load(file);
        assets.Reload(id);
        await assets.SettledAsync();
        app.Step(0);
        Assert.Equal(AssetState.Failed, assets.GetState(existing));

        await assets.WriteFileAsync("assets/paint.mat", "id = \"m111111111\"\ncolor = \"blue\"\n"u8.ToArray());
        Assert.Equal(existing, assets.Load(file));
        await assets.SettledAsync();
        app.Step(0);
        Assert.Equal("blue", assets.GetData<TestMaterial>(existing)?.Color);
    }

    [Fact]
    public async Task AFailedIdLookupDoesNotDisplaceAnAlreadyLoadedPathWhenAnIdIsAssigned()
    {
        const string file = "game.material:assets/paint.mat";
        const string id = "game.material:m111111111";
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/paint.mat"] = "color = \"red\"\n",
        });
        var plugin = new PluginDefinition("game.assets", register: [MakeMaterialKind(), source]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var assets = app.Assets;
        var original = assets.Load(file);
        var failed = assets.Load(id);
        await assets.SettledAsync();
        app.Step(0);
        Assert.Equal(AssetState.Failed, assets.GetState(failed));

        await assets.WriteFileAsync("assets/paint.mat", "id = \"m111111111\"\ncolor = \"red\"\n"u8.ToArray());
        Assert.Equal(original, assets.Load(file));
        Assert.Equal(original, assets.Load(id));
        Assert.Equal(id, assets.ResolveCanonicalForHash(original));
        Assert.Equal("red", assets.GetData<TestMaterial>(failed)?.Color);
        Assert.Single(assets.GetEntries("game.material"));
    }

    [Fact]
    public async Task AddingAnAssetIdPreservesTheHandleAcrossAllFileOperations()
    {
        const string path = "game.material:assets/paint.mat";
        const string id = "game.material:m111111111";
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/paint.mat"] = "color = \"red\"\n",
        });
        var plugin = new PluginDefinition("game.assets", register: [MakeMaterialKind(), source]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var assets = app.Assets;
        var handle = assets.Load(path);
        await assets.SettledAsync();
        app.Step(0);
        await assets.WriteFileAsync("assets/paint.mat", "id = \"m111111111\"\ncolor = \"blue\"\n"u8.ToArray());
        Assert.Equal(id, assets.ResolveCanonicalForHash(handle));
        Assert.Equal(handle, assets.Lookup(id));
        Assert.True(assets.Release(id));
        app.Step(0);
        Assert.Equal(AssetState.Released, assets.GetState(handle));
        Assert.Equal(handle, assets.Load(id));
        await assets.SettledAsync();
        app.Step(0);
        Assert.Equal("blue", assets.GetData<TestMaterial>(handle)?.Color);
        Assert.Equal(handle, await assets.PreviewJsonAsync(id, new JsonObject { ["color"] = "yellow" }));
        Assert.Equal(handle, assets.Reload(path));
        Assert.Equal(handle, assets.Replace(id, new TestMaterial("green", 0)));
        await assets.SettledAsync();
        app.Step(0);
        Assert.Equal("green", assets.GetData<TestMaterial>(handle)?.Color);
        Assert.Equal(id, Assert.Single(assets.GetEntries()).Ref);
    }

    [Fact]
    public async Task PendingLoadsBecomeReadyWhenGameTimeIsStopped()
    {
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/menu.mat"] = "id = \"m111111111\"\ncolor = \"red\"\n",
        });
        var plugin = new PluginDefinition("game.menu", register: [MakeTextureKind(), MakeMaterialKind(), source]);
        await using var app = App.Create(new AppOptions([plugin]));
        await app.StartAsync();
        var handle = app.Assets.Load("game.material:assets/menu.mat");
        await app.Assets.SettledAsync();
        app.Clock.Scale = 0;
        app.Step(5);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo(handle)!.State);
        Assert.Equal("red", app.Assets.GetData<TestMaterial>(handle)!.Color);
    }

    [Fact]
    public async Task AssetStoreLoadsPreviewsReleasesAndCascadeReleasesWithoutTouchingExternallyReferencedDeps()
    {
        var texKind = MakeTextureKind();
        var matKind = MakeMaterialKind();
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/shared.tex"] = "id = \"t111111111\"\nshared-pixels",
            ["assets/unique.tex"] = "id = \"t222222222\"\nunique-pixels",
            ["assets/a.mat"] = "id = \"m111111111\"\ncolor = \"red\"\ntexture = \"game.texture:t222222222\"\n",
            ["assets/b.mat"] = "id = \"m222222222\"\ncolor = \"blue\"\ntexture = \"game.texture:t111111111\"\n",
            ["assets/c.mat"] = "id = \"m333333333\"\ncolor = \"green\"\ntexture = \"game.texture:t111111111\"\n",
        });

        var holder = ComponentDefinition.Define("game.Holder", ComponentSchema.Create(("mat", FieldSchema.AssetRef("game.material"))));
        var plugin = new PluginDefinition("game.assets", register: [texKind, matKind, src, holder]);
        var app = App.Create(new AppOptions(Plugins: [plugin]));
        await using (app)
        {
            await app.StartAsync();

            var ha = app.Assets.Load("game.material:assets/a.mat");
            var hb = app.Assets.Load("game.material:m222222222");
            var hc = app.Assets.Load("game.material:m333333333");
            await app.Assets.SettledAsync();

            // Loads do not take effect until the next Step's icicle.applyAssetLoads.
            Assert.Equal(AssetState.Loading, app.Assets.GetInfo(ha)!.State);

            app.Step(1.0 / 60.0);
            Assert.Equal(AssetState.Ready, app.Assets.GetInfo(ha)!.State);
            Assert.Equal("red", app.Assets.GetData<TestMaterial>(ha)!.Color);

            // Preview updates data in memory without writing to disk; Reload restores disk value.
            await app.Assets.PreviewJsonAsync("game.material:m111111111", new JsonObject { ["color"] = "gold" });
            await app.Assets.SettledAsync();
            app.Step(1.0 / 60.0);
            Assert.Equal("gold", app.Assets.GetData<TestMaterial>(ha)!.Color);
            Assert.True(app.Assets.GetInfo(ha)!.Previewed);
            Assert.True(src.TryGetText("assets/a.mat", out var diskText));
            Assert.Contains("red", diskText, StringComparison.Ordinal);

            app.Assets.Reload("game.material:m111111111");
            await app.Assets.SettledAsync();
            app.Step(1.0 / 60.0);
            Assert.Equal("red", app.Assets.GetData<TestMaterial>(ha)!.Color);
            Assert.False(app.Assets.GetInfo(ha)!.Previewed);

            // Deferred release revoked by Load before Step.
            Assert.True(app.Assets.Release("game.material:m111111111"));
            var ha2 = app.Assets.Load("game.material:m111111111");
            Assert.Equal(ha, ha2);
            app.Step(1.0 / 60.0);
            Assert.Equal(AssetState.Ready, app.Assets.GetInfo(ha)!.State);

            // CascadeRelease on 'a' releases 'unique.tex' too (only referenced by 'a').
            var releasedA = AssetReferrers.CascadeRelease(app.World, "game.material:m111111111");
            Assert.Equal(["game.material:m111111111", "game.texture:t222222222"], releasedA);
            app.Step(1.0 / 60.0);
            Assert.Equal(AssetState.Released, app.Assets.GetInfo(ha)!.State);
            Assert.Equal(AssetState.Released, app.Assets.GetInfo("game.texture:t222222222")!.State);

            // CascadeRelease on 'b' must NOT release 'shared.tex' because 'c' still depends on it.
            app.World.Spawn(holder.Init(("mat", hc)));
            var releasedB = AssetReferrers.CascadeRelease(app.World, "game.material:m222222222");
            Assert.Equal(["game.material:m222222222"], releasedB);
            app.Step(1.0 / 60.0);
            Assert.Equal(AssetState.Ready, app.Assets.GetInfo("game.texture:t111111111")!.State);
        }
    }

    [Fact]
    public async Task ConcurrentSubassetsShareOneImportWithoutReusingItOnReload()
    {
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var mesh = AssetKindDefinition.DefineSync("game.mesh", static (bytes, _) => Encoding.UTF8.GetString(bytes));
        var importer = new ImporterDefinition("game.glb", 1, [".glb"], ["game.mesh"],
            importAsync: async ctx =>
            {
                var call = Interlocked.Increment(ref calls);
                await resume.Task;
                return new Dictionary<string, byte[]>
                {
                    ["A"] = Encoding.UTF8.GetBytes($"a{call}"),
                    ["B"] = Encoding.UTF8.GetBytes($"b{call}"),
                };
            });
        var src = MemoryAssetSource.FromText("game.src", new Dictionary<string, string> { ["assets/site.glb"] = "site" });
        var plugin = new PluginDefinition("game.imp", register: [mesh, importer, src]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        const string first = "game.mesh:assets/site.glb#A";
        var a = app.Assets.Load(first);
        var b = app.Assets.Load("game.mesh:assets/site.glb#B");
        app.Assets.Reload(first);
        resume.SetResult();
        await app.Assets.SettledAsync();
        app.Step(1d / 60);
        Assert.Equal(2, calls);
        Assert.Equal("a2", app.Assets.GetData<string>(a));
        Assert.Equal("b1", app.Assets.GetData<string>(b));
    }

    [Fact]
    public async Task ImportCacheBakedSourceAndAssetAssignerAndExtractWorkEndToEnd()
    {
        var importCalls = 0;
        var hostFiles = new InMemoryHostFiles();
        var meshKind = AssetKindDefinition.DefineSync("game.mesh", static (b, _) => Encoding.UTF8.GetString(b));
        var matKind = MakeMaterialKind();
        var glbImporter = new ImporterDefinition(
            id: "game.glb",
            version: 1,
            extensions: [".glb"],
            produces: ["game.mesh", "game.material"],
            defaults: new JsonObject { ["scale"] = 1.0 },
            kindOf: static sub => sub.StartsWith("mat/", StringComparison.Ordinal) ? "game.material" : "game.mesh",
            remap: static (sub, newRef) => new JsonObject { ["remap"] = new JsonObject { [sub] = newRef } },
            importAsync: async ctx =>
            {
                importCalls++;
                var srcBytes = await ctx.ReadAsync(ctx.Path);
                var scale = ctx.Settings.Number("scale");
                ctx.EmitChunk("lod0", [1, 2, 3, 4]);
                return new Dictionary<string, byte[]>(StringComparer.Ordinal)
                {
                    ["mesh/Box"] = Encoding.UTF8.GetBytes($"box:{srcBytes.Length}:s={scale}"),
                    ["mat/Body"] = Encoding.UTF8.GetBytes("{\"color\":\"amber\"}"),
                };
            });

        var src = MemoryAssetSource.FromText("game.src", new Dictionary<string, string>
        {
            ["assets/cube.glb"] = "GLB-DATA",
            ["src/Game.cs"] = "class Game {}",
            ["assets/orphan.uid"] = "id = \"a123456789\"\n",
        });

        var plugin = new PluginDefinition("game.imp", register: [meshKind, matKind, glbImporter, src]);
        var app = App.Create(new AppOptions(Plugins: [plugin], Host: new MultithreadedHost(files: hostFiles)));
        await using (app)
        {
            await app.StartAsync();

            // Assign missing IDs for .glb (.import sidecar) and .cs (.uid sidecar) and report orphan.
            var assigned = await AssetAssigner.AssignIdsAsync(app.Assets);
            Assert.Equal(2, assigned.Assigned.Count);
            Assert.Contains(assigned.Problems, p => p.Path == "assets/orphan.uid");
            Assert.True(src.ContainsFile("assets/cube.glb.import"));
            Assert.True(src.ContainsFile("src/Game.cs.uid"));

            // First import misses cache and populates .icicle/cache/imports/*.bin + chunks.
            var hm = app.Assets.Load("game.mesh:assets/cube.glb#mesh/Box");
            await app.Assets.SettledAsync();
            app.Step(1.0 / 60.0);
            Assert.Equal(1, importCalls);
            Assert.Equal("box:8:s=1", app.Assets.GetData<string>(hm));
            var chunk = await app.Assets.ReadChunkAsync("assets/cube.glb", "lod0");
            Assert.Equal([1, 2, 3, 4], chunk);
            var cubeId = app.Assets.Index.IdOf("assets/cube.glb");
            Assert.NotNull(cubeId);
            Assert.Equal([1, 2, 3, 4], await app.Assets.ReadChunkAsync($"{cubeId}#mesh/Box", "lod0"));

            // Reload hits ImportCache without re-running importer!
            app.Assets.Reload("game.mesh:assets/cube.glb#mesh/Box");
            await app.Assets.SettledAsync();
            app.Step(1.0 / 60.0);
            Assert.Equal(1, importCalls);

            // Modifying .import settings changes ImportKey and invalidates cache.
            await AssetAuthoring.ConfigureAsync(app.Assets, "assets/cube.glb", new JsonObject { ["scale"] = 2.5 });
            app.Assets.Reload("game.mesh:assets/cube.glb#mesh/Box");
            await app.Assets.SettledAsync();
            app.Step(1.0 / 60.0);
            Assert.Equal(2, importCalls);
            Assert.Equal("box:8:s=2.5", app.Assets.GetData<string>(hm));

            // Extract imported sub-asset material into standalone .mat and remap .import.
            var (destPath, newRef, newId, _, _) = await AssetAuthoring.ExtractAsync(
                app.Assets,
                "game.material:assets/cube.glb#mat/Body",
                "assets/body.mat");
            Assert.Equal("assets/body.mat", destPath);
            Assert.True(AssetId.IsValid(newId));
            Assert.Equal($"game.material:{newId}", newRef);
            Assert.True(src.TryGetText("assets/cube.glb.import", out var impText));
            Assert.Contains(newRef, impText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ParsesAllRealExampleProjectManifestsAndSupportsCSharpGameEntry()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IcicleEngine.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var manifests = new[] { "Templates", "Examples" }
            .SelectMany(top => Directory.EnumerateFiles(Path.Combine(dir!.FullName, top), "project.icicle", SearchOption.AllDirectories)).ToArray();
        Assert.True(manifests.Length >= 8);
        foreach (var file in manifests)
        {
            var m = ProjectManifestCodec.FromToml(File.ReadAllText(file));
            Assert.Equal("icicle.project@2", m.Format);
            var roundTrip = ProjectManifestCodec.FromToml(ProjectManifestCodec.ToToml(m));
            Assert.Equal(m.Game, roundTrip.Game);
            Assert.Equal(m.Assets, roundTrip.Assets);
            Assert.Equal(m.Code, roundTrip.Code);
        }

        // C# entry point is accepted.
        var csManifest = ProjectManifestCodec.FromToml("""
            format = "icicle.project@2"
            game = "icicle.script:src/Game.cs"
            assets = "assets"
            code = "src"
            
            [settings]
            storageId = "0123456789abcdef0123456789abcdef"
            """);
        Assert.Equal("icicle.script:src/Game.cs", csManifest.Game);

        // Overlapping assets/code directories are rejected.
        var err = Assert.Throws<IcicleError>(() => ProjectManifestCodec.FromToml("""
            format = "icicle.project@2"
            game = "icicle.script:src/Game.cs"
            assets = "assets"
            code = "assets/src"
            
            [settings]
            storageId = "0123456789abcdef0123456789abcdef"
            """));
        Assert.Equal(IcicleErrorCodes.InvalidInput, err.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n[settings]\nlang = \"zh\"\n")]
    public void ProjectManifestWithoutStorageIdIsRejected(string settings)
    {
        var err = Assert.Throws<IcicleError>(() => ProjectManifestCodec.FromToml($"""
            format = "icicle.project@2"
            game = "icicle.script:src/Game.cs"
            assets = "assets"
            code = "src"
            {settings}
            """));
        Assert.Equal(IcicleErrorCodes.InvalidInput, err.Code);
        Assert.Equal("settings.storageId", err.Path);
        Assert.Contains("icicle ids --fix", err.Hint);

        var manifest = ProjectManifestCodec.FromToml("""
            format = "icicle.project@2"
            game = "icicle.script:src/Game.cs"
            assets = "assets"
            code = "src"

            [settings]
            storageId = "0123456789abcdef0123456789abcdef"
            """);
        Assert.Equal("0123456789abcdef0123456789abcdef", manifest.StorageId);
        Assert.Equal(manifest.StorageId, ProjectManifestCodec.FromToml(ProjectManifestCodec.ToToml(manifest)).StorageId);
    }

    [Fact]
    public async Task SceneRoundTripVersionMigrationSceneInstanceAndComponentSnippetWork()
    {
        var matKind = MakeMaterialKind();
        var reqBase = ComponentDefinition.Define("game.Base", ComponentSchema.Create(("flag", FieldSchema.U32)));
        var health = ComponentDefinition.Define(
            "game.Health",
            ComponentSchema.Create(
                ("hp", FieldSchema.F32.Default(100f).Bounds(0, 1000)),
                ("maxHp", FieldSchema.F32.Default(100f).Bounds(1, 1000))),
            version: 3,
            requires: [reqBase],
            migrations: new Dictionary<int, Func<JsonNode?, JsonNode?>>
            {
                [1] = static old => new JsonObject { ["hp"] = ((JsonObject)old!)["value"]!.GetValue<double>() * 2.0 },
                [2] = static old =>
                {
                    var o = (JsonObject)old!.DeepClone();
                    o["maxHp"] = 200.0;
                    return o;
                },
            });
        var render = ComponentDefinition.Define("game.Render", ComponentSchema.Create(("mat", FieldSchema.AssetRef("game.material"))));
        var link = ComponentDefinition.Define("game.Link", ComponentSchema.Create(("target", FieldSchema.EntityRef)));

        var prefabToml = """
            id = "p123456789"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 3

            [[entities]]
            id = "inner"

            [entities.components."game.Health"]
            hp = 55.0
            """;
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/prefab.scene"] = prefabToml,
        });

        var plugin = new PluginDefinition(
            "game.scene",
            requires: [TransformPlugin.Instance, HostInputPlugin.Instance],
            register: [matKind, reqBase, health, render, link, src]);

        var app = App.Create(new AppOptions(Plugins: [plugin]));
        await using (app)
        {
            await app.StartAsync();

            // Verify icicle.spawnSceneInstances runs before icicle.input.drain in First.
            var firstSched = app.GetScheduleReport().Schedules.Single(s => s.Id == CoreSchedules.First);
            var ids = firstSched.Systems.Select(s => s.Id).ToList();
            Assert.True(ids.IndexOf(AssetStore.ApplySystemId) < ids.IndexOf(SceneCodec.SpawnSceneInstancesSystemId));
            Assert.True(ids.IndexOf(SceneCodec.SpawnSceneInstancesSystemId) < ids.IndexOf(HostInputPlugin.DrainSystemId));

            // Anonymous inline asset round-trip & WorldHasher auto-resolution.
            var inlineMat = app.Assets.LoadInline("game.material", new JsonObject { ["color"] = "cyan" });
            var prefabHandle = app.Assets.Load("icicle.scene:assets/prefab.scene");
            await app.Assets.SettledAsync();
            app.Step(1.0 / 60.0);

            var hero = app.World.Spawn(
                CoreComponents.SceneId.Init("hero"),
                health.Init(("hp", 80f)),
                render.Init(("mat", inlineMat)));
            var buddy = app.World.Spawn(
                CoreComponents.SceneId.Init("buddy"),
                link.Init(("target", hero)),
                CoreComponents.ChildOf.Init(("parent", hero)));
            var inst = app.World.Spawn(
                CoreComponents.SceneId.Init("prop"),
                SceneComponents.SceneInstance.Init(("scene", prefabHandle)));

            // Step spawns the SceneInstance's derived subtree with prefixed SceneId "prop/inner".
            app.Step(1.0 / 60.0);
            var inner = app.World.FindBySceneId("prop/inner");
            Assert.True(inner.HasValue);
            Assert.True(ValueCodec.IsInsideSceneInstance(app.World, inner!.Value));
            Assert.Equal("ready", SceneCodec.GetSceneInstanceState(app.World, inst)!.State);

            // SaveScene omits all-default required component game.Base AND derived SceneInstance subtree!
            var hashBefore = WorldHasher.Compute(app.World).Hash;
            var saved = SceneCodec.SaveScene(app.World);
            var toml = SceneCodec.SceneText(saved.Scene, app.Registry);
            Assert.DoesNotContain("game.Base", toml, StringComparison.Ordinal);
            Assert.DoesNotContain("prop/inner", toml, StringComparison.Ordinal);

            // Parse TOML and reload in Replace mode -> identical WorldHash!
            var parsed = SceneCodec.ParseScene(toml);
            SceneCodec.LoadScene(app.World, parsed, SceneLoadMode.Replace);
            await app.Assets.SettledAsync();
            app.Step(1.0 / 60.0);
            // Adjust Time/frame isn't equal after step, so compare reload directly before stepping.
            SceneCodec.LoadScene(app.World, parsed, SceneLoadMode.Replace);
            app.Assets.ApplyPending();
            Assert.Equal(hashBefore, WorldHasher.Compute(app.World).Hash);

            // Chained v1 -> v2 -> v3 component migration on LoadScene.
            var oldScene = new JsonObject
            {
                ["format"] = "icicle.scene@1",
                ["components"] = new JsonObject { ["game.Health"] = 1 },
                ["entities"] = new JsonArray(new JsonObject
                {
                    ["id"] = "migrated",
                    ["components"] = new JsonObject
                    {
                        ["game.Health"] = new JsonObject { ["value"] = 30.0 },
                    },
                }),
            };
            var spawned = SceneCodec.LoadScene(app.World, oldScene, SceneLoadMode.Merge);
            var hRec = app.World.Get(spawned[0], health)!;
            Assert.Equal(60f, (float)hRec["hp"]!);
            Assert.Equal(200f, (float)hRec["maxHp"]!);

            // Bounds violation throws SceneError without mutating World.
            var aliveBefore = app.World.AliveEntityCount;
            var badScene = new JsonObject
            {
                ["format"] = "icicle.scene@1",
                ["components"] = new JsonObject { ["game.Health"] = 3 },
                ["entities"] = new JsonArray(new JsonObject
                {
                    ["id"] = "oob",
                    ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 5000.0 } },
                }),
            };
            Assert.Throws<SceneError>(() => SceneCodec.LoadScene(app.World, badScene, SceneLoadMode.Merge));
            Assert.Equal(aliveBefore, app.World.AliveEntityCount);

            // ComponentSnippet copy/paste round-trip.
            var copy = ComponentSnippet.Copy(app.World, spawned[0], ["game.Health"]);
            var blank = app.World.Spawn(CoreComponents.SceneId.Init("blank"));
            var pasted = ComponentSnippet.Paste(app.World, [blank], copy.Text);
            Assert.Equal(["game.Health"], pasted.Components);
            Assert.Equal(60f, (float)app.World.Get(blank, health)!["hp"]!);

            // WorldDetail & DiffWorlds report field-level delta.
            var d1 = SceneCodec.GetWorldDetail(app.World);
            app.World.Insert(blank, health.Init(("hp", 12f), ("maxHp", 200f)));
            var d2 = SceneCodec.GetWorldDetail(app.World);
            var diffs = SceneCodec.DiffWorlds(d1, d2);
            Assert.Contains(diffs, d => d.Path == "entities.blank.components.game.Health.hp");
        }
    }

    [Fact]
    public async Task AssetStoreTryGetGenerationGetStateAndCachedRefSkipDescribeAndTrackLifecycle()
    {
        var describeCalls = 0;
        var kind = AssetKindDefinition.DefineSync(
            "game.clip",
            static (bytes, _) => Encoding.UTF8.GetString(bytes),
            extensions: [".clip"],
            describe: s =>
            {
                describeCalls++;
                return new JsonObject { ["len"] = s.Length };
            });
        var src = MemoryAssetSource.FromText("game.src", new Dictionary<string, string>
        {
            ["sfx/hit.clip"] = "bang",
        });
        await using var app = App.Create(new AppOptions(Plugins: [new PluginDefinition("game.assets", register: [kind, src])]));
        await app.StartAsync();
        var store = app.Assets;

        Assert.False(store.TryGetGeneration(AssetHandle.None, out var noneGen));
        Assert.Equal(0, noneGen);
        Assert.Null(store.GetState(AssetHandle.None));
        Assert.False(store.TryGetGeneration(999u, out _));
        Assert.Null(store.GetState(999u));

        var handle = store.Load("game.clip:sfx/hit.clip");
        Assert.True(store.TryGetGeneration(handle, out var g1));
        Assert.Equal(1, g1);
        Assert.Equal(AssetState.Loading, store.GetState(handle));

        await store.SettledAsync();
        store.ApplyPending();
        Assert.Equal(AssetState.Ready, store.GetState(handle));
        Assert.Equal("game.clip:sfx/hit.clip", ValueCodec.RefOf(app.World, handle));
        Assert.Equal(0, describeCalls);

        // Reload bumps generation; rename refreshes cached Ref; release transitions state.
        src.SetText("sfx/hit.clip", "boom");
        store.Reload("game.clip:sfx/hit.clip");
        await store.SettledAsync();
        store.ApplyPending();
        Assert.True(store.TryGetGeneration(handle, out var g2));
        Assert.Equal(2, g2);

        store.RenameTrackedFile("sfx/hit.clip", "sfx/boom.clip");
        Assert.Equal("game.clip:sfx/boom.clip", ValueCodec.RefOf(app.World, handle));
        Assert.Equal(0, describeCalls);

        Assert.True(store.Release("game.clip:sfx/boom.clip"));
        store.ApplyPending();
        Assert.Equal(AssetState.Released, store.GetState(handle));

        // Slot array growth past initial capacity keeps lock-free reads valid.
        uint lastHandle = 0;
        for (var i = 0; i < 80; i++)
            lastHandle = store.Create($"game.clip:#anon/{i}", $"d{i}");
        store.ApplyPending();
        Assert.True(store.TryGetGeneration(lastHandle, out var lastGen));
        Assert.Equal(1, lastGen);
        Assert.Equal(AssetState.Ready, store.GetState(lastHandle));
        Assert.True(store.TryGetGeneration(handle, out _));
    }

    [Fact]
    public async Task SpawnSceneInstancesAllocatesNothingPerInstanceWhenNothingChanged()
    {
        var tag = ComponentDefinition.Define("game.Prop", ComponentSchema.Create(("v", FieldSchema.U32)));
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/prop.scene"] = """
                id = "q123456789"
                format = "icicle.scene@1"

                [components]
                "game.Prop" = 1

                [[entities]]
                id = "inner"

                [entities.components."game.Prop"]
                v = 1
                """,
        });
        var plugin = new PluginDefinition("game.alloc", register: [tag, src]);
        var app = App.Create(new AppOptions(Plugins: [plugin], ExecutorMode: ExecutorMode.Single, Profile: false));
        await using (app)
        {
            await app.StartAsync();
            var prefab = app.Assets.Load("icicle.scene:assets/prop.scene");
            await app.Assets.SettledAsync();
            for (var i = 0; i < 8; i++) app.Step(1.0 / 60.0);
            Assert.Equal(AssetState.Ready, app.Assets.GetState(new AssetHandle(prefab)));

            long StepAlloc() => Allocations.Measure(() => app.Step(1.0 / 60.0));

            var withoutInstances = StepAlloc();
            for (var i = 0; i < 1000; i++)
                app.World.Spawn(SceneComponents.SceneInstance.Init(("scene", prefab)));
            for (var i = 0; i < 8; i++) app.Step(1.0 / 60.0);
            Assert.Equal(1000, app.World.Archetypes.Where(a => a.Has(tag)).Sum(a => a.Chunks.Sum(c => c.Length)));

            var withInstances = StepAlloc();
            Assert.True(
                withInstances - withoutInstances < 1024,
                $"Step allocated {withInstances} bytes with 1000 settled Scene Instances vs {withoutInstances} without.");
        }
    }
}

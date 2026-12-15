using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class SubSceneLifecycleTests
{
    private const string SceneRef = "icicle.scene:assets/zone.scene";
    private const uint Scene = 7u;
    private const uint VariantBase = 3u;

    private static (World World, Entity Owner) NewWorld()
    {
        var world = new World(new RegistryBuilder().Build());
        return (world, world.Spawn());
    }

    private static SceneSpawn.Job NewJob(World world, Entity owner) =>
        new(world, new PreparedScenePlan([], [], [], owner));

    private static SubSceneLifecycle At(SubScenePhase phase, World world, Entity owner)
    {
        var t = new SubSceneLifecycle();
        if (phase == SubScenePhase.Unloaded) return t;
        t.BeginLoad(SceneRef, Scene, cascadeRelease: true);
        if (phase == SubScenePhase.Loading) return t;
        if (phase == SubScenePhase.Failed)
        {
            t.Fail("boom");
            return t;
        }
        t.Promote(NewJob(world, owner), new HashSet<uint> { Scene, VariantBase }, totalEntities: 4);
        if (phase == SubScenePhase.Spawning) return t;
        t.CompleteSpawn();
        if (phase == SubScenePhase.Loaded) return t;
        _ = t.BeginUnload([owner], reload: false);
        return t;
    }

    public static TheoryData<string, string, string?> Table => new()
    {
        { "BeginLoad", "Unloaded", "Loading" },
        { "BeginLoad", "Loading", null },
        { "BeginLoad", "Failed", null },
        { "Promote", "Loading", "Spawning" },
        { "Promote", "Unloaded", null },
        { "Promote", "Spawning", null },
        { "CompleteSpawn", "Spawning", "Loaded" },
        { "CompleteSpawn", "Loading", null },
        { "BeginUnload", "Loading", "Unloading" },
        { "BeginUnload", "Spawning", "Unloading" },
        { "BeginUnload", "Loaded", "Unloading" },
        { "BeginUnload", "Unloading", "Unloading" },
        { "BeginUnload", "Unloaded", null },
        { "BeginUnload", "Failed", null },
        { "CancelUnload", "Unloading", "Loading" },
        { "CancelUnload", "Loaded", null },
        { "Reset", "Unloaded", "Unloaded" },
        { "Reset", "Loading", "Unloaded" },
        { "Reset", "Unloading", "Unloaded" },
        { "Reset", "Failed", "Unloaded" },
        { "Fail", "Loading", "Failed" },
        { "Fail", "Spawning", "Failed" },
        { "Fail", "Unloaded", null },
        { "Fail", "Loaded", null },
        { "Fail", "Unloading", null },
        { "Fail", "Failed", null },
        { "FailRequest", "Unloaded", "Failed" },
        { "FailRequest", "Loading", null },
        { "FailRequest", "Failed", null },
        { "Progress", "Spawning", "Spawning" },
        { "Progress", "Unloading", "Unloading" },
        { "Progress", "Loading", null },
        { "Progress", "Loaded", null },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void TransitionMovesToItsPhaseOrRefusesFromAnyOther(string transition, string from, string? to)
    {
        var (world, owner) = NewWorld();
        using var _ = world;
        var t = At(Enum.Parse<SubScenePhase>(from), world, owner);
        Action act = transition switch
        {
            "BeginLoad" => () => t.BeginLoad(SceneRef, Scene, cascadeRelease: true),
            "Promote" => () => t.Promote(NewJob(world, owner), null, totalEntities: 1),
            "CompleteSpawn" => t.CompleteSpawn,
            "BeginUnload" => () => t.BeginUnload([owner], reload: false),
            "CancelUnload" => t.CancelUnload,
            "Reset" => () => t.Reset(reload: false),
            "Fail" => () => t.Fail("boom"),
            "FailRequest" => () => t.FailRequest(SceneRef, cascadeRelease: true, "boom"),
            "Progress" => () => t.Progress(2u),
            _ => throw new ArgumentOutOfRangeException(nameof(transition)),
        };

        if (to is not null)
        {
            act();
            Assert.Equal(Enum.Parse<SubScenePhase>(to), t.Phase);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(act);
            Assert.Equal(Enum.Parse<SubScenePhase>(from), t.Phase);
        }
    }

    [Fact]
    public void LoadingRecordsTheRequestAndHoldsOnlyItsScene()
    {
        var t = new SubSceneLifecycle();
        Assert.False(t.IsActive);
        Assert.Empty(t.HeldHandles);

        t.BeginLoad(SceneRef, Scene, cascadeRelease: false);

        Assert.Equal(SceneRef, t.CanonicalSceneRef);
        Assert.Equal(Scene, t.SceneHandle);
        Assert.False(t.CascadeRelease);
        Assert.False(t.PendingReload);
        Assert.Null(t.VariantChainHandles);
        Assert.Null(t.Error);
        Assert.True(t.IsActive);
        Assert.Equal([Scene], t.HeldHandles);
        Assert.True(t.Holds(Scene));
        Assert.False(t.Holds(VariantBase));
        Assert.False(t.Holds(0u));
    }

    [Fact]
    public void SpawningHoldsTheVariantChainUntilTheSubSceneStopsBeingActive()
    {
        var (world, owner) = NewWorld();
        using var _ = world;
        var t = At(SubScenePhase.Spawning, world, owner);

        Assert.NotNull(t.SpawnJob);
        Assert.Equal(0u, t.SpawnedEntities);
        Assert.Equal(4u, t.TotalEntities);
        Assert.Equal([Scene, VariantBase], t.HeldHandles);
        Assert.True(t.Holds(VariantBase));

        t.CompleteSpawn();
        Assert.Null(t.SpawnJob);
        Assert.True(t.Holds(VariantBase));

        Assert.Equal(0u, t.BeginUnload([owner, owner], reload: false));
        Assert.Equal(SubScenePhase.Unloading, t.Phase);
        Assert.Equal(2u, t.SpawnedEntities);
        Assert.NotNull(t.DespawnJob);
        Assert.True(t.Holds(Scene));
        Assert.True(t.Holds(VariantBase));

        Assert.Equal(Scene, t.Reset(reload: false));
        Assert.False(t.IsActive);
        Assert.Empty(t.HeldHandles);
    }

    [Fact]
    public void FailingKeepsTheSceneHandleForTheReleaseButHoldsNothing()
    {
        var (world, owner) = NewWorld();
        using var _ = world;
        var t = At(SubScenePhase.Spawning, world, owner);
        t.Progress(3u);

        t.Fail("spawn broke");

        Assert.Equal("spawn broke", t.Error);
        Assert.Null(t.SpawnJob);
        Assert.Equal(0u, t.SpawnedEntities);
        Assert.Equal(4u, t.TotalEntities);
        Assert.Equal(Scene, t.SceneHandle);
        Assert.False(t.IsActive);
        Assert.False(t.Holds(Scene));
        Assert.Equal(Scene, t.ReleaseHandle);

        Assert.Equal(Scene, t.Reset(reload: false));
        Assert.Null(t.Error);
        Assert.Equal(0u, t.SceneHandle);
        Assert.Equal(string.Empty, t.CanonicalSceneRef);
        Assert.Equal(0u, t.TotalEntities);
    }

    [Fact]
    public void UnloadingForAReloadKeepsTheSceneUntilTheReloadIsDropped()
    {
        var (world, owner) = NewWorld();
        using var _ = world;
        var t = At(SubScenePhase.Loaded, world, owner);

        Assert.Equal(0u, t.BeginUnload([owner], reload: true));
        Assert.True(t.PendingReload);
        Assert.Equal(0u, t.ReleaseHandle);

        t.DropReload();
        Assert.False(t.PendingReload);
        Assert.Equal(Scene, t.ReleaseHandle);

        var reloading = At(SubScenePhase.Loaded, world, owner);
        Assert.Equal(0u, reloading.BeginUnload([], reload: true));
        Assert.Equal(SubScenePhase.Unloaded, reloading.Phase);
        Assert.True(reloading.PendingReload);

        reloading.BeginLoad(SceneRef, Scene, cascadeRelease: true);
        Assert.False(reloading.PendingReload);
    }

    [Fact]
    public void UnloadWithNothingToDespawnReleasesTheSceneOnlyWithCascadeRelease()
    {
        var cascading = new SubSceneLifecycle();
        cascading.BeginLoad(SceneRef, Scene, cascadeRelease: true);
        Assert.Equal(Scene, cascading.BeginUnload([], reload: false));
        Assert.Equal(SubScenePhase.Unloaded, cascading.Phase);

        var keeping = new SubSceneLifecycle();
        keeping.BeginLoad(SceneRef, Scene, cascadeRelease: false);
        Assert.Equal(0u, keeping.BeginUnload([], reload: false));
        Assert.Equal(SubScenePhase.Unloaded, keeping.Phase);
    }

    [Fact]
    public void CancelledUnloadSpawnsTheSameSceneAgain()
    {
        var (world, owner) = NewWorld();
        using var _ = world;
        var t = At(SubScenePhase.Unloading, world, owner);

        t.CancelUnload();

        Assert.Null(t.DespawnJob);
        Assert.Equal(0u, t.SpawnedEntities);
        Assert.Equal(0u, t.TotalEntities);
        Assert.Equal(Scene, t.SceneHandle);
        Assert.Equal(SceneRef, t.CanonicalSceneRef);
        Assert.Equal([Scene, VariantBase], t.HeldHandles);
    }

    [Theory]
    [InlineData("Unloaded", "unloaded")]
    [InlineData("Loading", "loading")]
    [InlineData("Spawning", "spawning")]
    [InlineData("Loaded", "loaded")]
    [InlineData("Unloading", "unloading")]
    [InlineData("Failed", "failed")]
    public void PhaseKeepsItsSubSceneStateWireName(string phase, string wire) =>
        Assert.Equal(wire, SubSceneLifecycle.WireName(Enum.Parse<SubScenePhase>(phase)));
}

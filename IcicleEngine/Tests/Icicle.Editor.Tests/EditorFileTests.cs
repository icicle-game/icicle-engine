using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;

namespace Icicle.Editor.Tests;

public sealed class EditorFileTests
{
    private const string Bad = "not = [valid";

    /// <summary>A file whose reads and writes can be held.</summary>
    private sealed class Disk : ILayoutStore
    {
        public string? Text { get; set; }
        public Queue<Task<string?>> Reads { get; } = new();
        public Queue<Task> Writes { get; } = new();

        public Task<string?> ReadAsync() => Reads.TryDequeue(out var held) ? held : Task.FromResult(Text);

        public async Task WriteAsync(string text)
        {
            if (Writes.TryDequeue(out var held)) await held;
            Text = text;
        }

        public string[] Names => [.. TomlCodec.Parse(Text!)["names"]!.AsArray().Select(static n => n!.GetValue<string>())];
    }

    /// <summary>An owner whose state is a list of names, empty by default.</summary>
    private sealed class Owner
    {
        public List<string> Names { get; } = [];
        public List<EditorToast> Toasts { get; } = [];
        public Disk Disk { get; set; } = new();
        public EditorFile File { get; }

        public Owner(int delayMs = 0) => File = new EditorFile(new EditorFileOptions(
            "names.toml",
            () => EditorFileStore.Of(Disk),
            Read: doc =>
            {
                if (doc["names"] is not JsonArray names) throw new InvalidDataException("It has no names.");
                Names.AddRange(names.Select(static n => n!.GetValue<string>()));
            },
            Write: () => new JsonObject { ["names"] = new JsonArray([.. Names.Select(static n => (JsonNode)n)]) },
            Toasts.Add,
            SaveDelayMs: delayMs));

        public Task OpenAsync()
        {
            Names.Clear();
            return File.LoadAsync();
        }

        public void Add(string name)
        {
            Names.Add(name);
            File.Save();
        }
    }

    private static string Text(params string[] names) =>
        TomlCodec.Emit(new JsonObject { ["names"] = new JsonArray([.. names.Select(static n => (JsonNode)n)]) });

    [Theory]
    [InlineData("io")]
    [InlineData("syntax")]
    [InlineData("content")]
    public async Task AFileThatCannotBeReadIsToastedOnceAndNotWrittenUntilALoadReadsIt(string failure)
    {
        var owner = new Owner { Disk = { Text = failure == "content" ? "other = 1\n" : Bad } };
        var stored = owner.Disk.Text;
        if (failure == "io") owner.Disk.Reads.Enqueue(Task.FromException<string?>(new IOException("Locked by another process.")));

        await owner.OpenAsync();
        owner.Add("a");
        owner.Add("b");
        await owner.File.FlushAsync();

        Assert.Equal(["a", "b"], owner.Names);
        Assert.Equal(stored, owner.Disk.Text);
        var toast = Assert.Single(owner.Toasts);
        Assert.Equal(ToastKind.Error, toast.Kind);
        Assert.Equal(
            "Couldn't read “names.toml”. Changes to it won't be saved until the project is opened again. Delete the file to reset it.",
            toast.Text(MessageCatalog.EnUs));
        Assert.Equal(
            failure switch
            {
                "io" => "Locked by another process.",
                "syntax" => Assert.ThrowsAny<FormatException>(static () => TomlCodec.Parse(Bad)).Message,
                _ => "It has no names.",
            },
            toast.Detail);

        owner.Disk.Text = Text("stored");
        await owner.OpenAsync();
        owner.Add("c");
        await owner.File.FlushAsync();
        Assert.Equal(["stored", "c"], owner.Disk.Names);
        Assert.Single(owner.Toasts);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n\t\n")]
    public async Task ABlankFileHoldsNothingAndIsSavedOver(string? blank)
    {
        var owner = new Owner { Disk = { Text = blank } };
        await owner.OpenAsync();
        Assert.Equal(blank, owner.Disk.Text);

        owner.Add("a");
        await owner.File.FlushAsync();

        Assert.Equal(["a"], owner.Disk.Names);
        Assert.Empty(owner.Toasts);
    }

    [Fact]
    public async Task AChangeMadeWhileTheFileIsReadIsWrittenOnTopOfWhatItHolds()
    {
        var owner = new Owner { Disk = { Text = Text("stored") } };
        var read = new TaskCompletionSource<string?>();
        owner.Disk.Reads.Enqueue(read.Task);

        var opened = owner.OpenAsync();
        owner.Add("new");
        await owner.File.FlushAsync();
        Assert.Equal(["stored"], owner.Disk.Names);

        read.SetResult(owner.Disk.Text);
        await opened;
        await owner.File.FlushAsync();
        Assert.Equal(["new", "stored"], owner.Disk.Names);
    }

    [Fact]
    public async Task WritesLandInTheOrderOfTheChangesAndAFailedOneStopsNone()
    {
        var owner = new Owner();
        await owner.OpenAsync();
        var slow = new TaskCompletionSource();
        owner.Disk.Writes.Enqueue(slow.Task);

        owner.Add("a");
        owner.Add("b");
        var written = owner.File.FlushAsync();
        Assert.False(written.IsCompleted);
        slow.SetException(new UnauthorizedAccessException("Denied."));
        await written;

        Assert.Equal(["a", "b"], owner.Disk.Names);
    }

    [Fact]
    public async Task OfFailedWritesInARowOnlyTheFirstIsToastedWithTheReason()
    {
        var owner = new Owner();
        var frame = new EditorTaskPump();
        await owner.OpenAsync();
        async Task AddAsync(string name)
        {
            frame.RunScoped(() => owner.Add(name));
            await owner.File.FlushAsync();
            frame.Drain();
        }
        Task FailAsync(string name)
        {
            owner.Disk.Writes.Enqueue(Task.FromException(new UnauthorizedAccessException("Denied.")));
            return AddAsync(name);
        }

        await FailAsync("a");
        await FailAsync("b");
        Assert.Null(owner.Disk.Text);
        var toast = Assert.Single(owner.Toasts);
        Assert.Equal((ToastKind.Error, "Denied."), (toast.Kind, toast.Detail));
        Assert.Equal("Couldn't save “names.toml”. Changes to it last until the editor closes.", toast.Text(MessageCatalog.EnUs));

        await AddAsync("c");
        Assert.Equal(["a", "b", "c"], owner.Disk.Names);
        Assert.Single(owner.Toasts);
        await FailAsync("d");
        Assert.Equal(2, owner.Toasts.Count);
    }

    [Fact]
    public async Task AFailedWriteIsToastedAgainForTheNextProject()
    {
        var owner = new Owner();
        var frame = new EditorTaskPump();
        for (var project = 1; project <= 2; project++)
        {
            owner.Disk = new Disk();
            await owner.OpenAsync();
            owner.Disk.Writes.Enqueue(Task.FromException(new UnauthorizedAccessException("Denied.")));
            frame.RunScoped(() => owner.Add("a"));
            await owner.File.FlushAsync();
            frame.Drain();
            Assert.Equal(project, owner.Toasts.Count);
        }
    }

    [Fact]
    public async Task ADelayedWriteGoesToTheProjectTheChangeWasMadeIn()
    {
        var owner = new Owner(delayMs: 60_000);
        await owner.OpenAsync();
        var first = owner.Disk;
        owner.Add("first");
        Assert.Null(first.Text);

        owner.Disk = new Disk { Text = Text("second") };
        await owner.OpenAsync();

        Assert.Equal(["first"], first.Names);
        Assert.Equal(["second"], owner.Disk.Names);
        Assert.Equal(["second"], owner.Names);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfTwoLoadsOnlyTheLaterOneLands(bool earlierFails)
    {
        var owner = new Owner();
        var (earlier, later) = (new TaskCompletionSource<string?>(), new TaskCompletionSource<string?>());
        owner.Disk.Reads.Enqueue(earlier.Task);
        owner.Disk.Reads.Enqueue(later.Task);

        var first = owner.OpenAsync();
        var second = owner.OpenAsync();
        later.SetResult(Text("later"));
        await second;
        if (earlierFails) earlier.SetException(new IOException("Locked by another process."));
        else earlier.SetResult(Text("earlier"));
        await first;

        Assert.Equal(["later"], owner.Names);
        Assert.Empty(owner.Toasts);
        owner.Add("a");
        await owner.File.FlushAsync();
        Assert.Equal(["later", "a"], owner.Disk.Names);
    }

    [Fact]
    public async Task AWriteWaitsForTheStateToSettleUnlessItIsFlushed()
    {
        var owner = new Owner(delayMs: 30);
        await owner.OpenAsync();
        owner.Add("a");
        owner.Add("b");
        Assert.Null(owner.Disk.Text);
        await owner.File.FlushAsync();
        Assert.Equal(["a", "b"], owner.Disk.Names);

        owner.Add("c");
        for (var i = 0; i < 500 && owner.Disk.Names.Length < 3; i++) await Task.Delay(10);
        Assert.Equal(["a", "b", "c"], owner.Disk.Names);
    }
}

using System.Text;
using System.Text.RegularExpressions;

namespace Icicle.Host.Native;

/// <summary>Atomic whole-file writes using sibling temporary files renamed into place.</summary>
public static partial class AtomicFile
{
    [GeneratedRegex(@"\.[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\.tmp$")]
    private static partial Regex WriteTempRegex();

    /// <summary>Whether <paramref name="path"/> names a temporary file created by <see cref="WriteWholeAsync"/>.</summary>
    public static bool IsWriteTemp(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return WriteTempRegex().IsMatch(path);
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> to <paramref name="file"/> whole or not at all, creating missing
    /// parent directories first and atomically replacing the target via a sibling temporary file.
    /// </summary>
    public static Task WriteWholeAsync(
        string file,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken = default) =>
        WriteStreamAsync(file, WriteBytes(bytes), flushToDisk: false, overwrite: true, cancellationToken);

    /// <summary>
    /// Writes a new <paramref name="file"/> whole; <see langword="false"/>, leaving what is there, when the path is taken.
    /// Of two creates of one path at most one succeeds.
    /// </summary>
    public static async Task<bool> CreateWholeAsync(
        string file,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await WriteStreamAsync(file, WriteBytes(bytes), flushToDisk: false, overwrite: false, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && Path.Exists(file))
        {
            return false;
        }
    }

    private static Func<FileStream, CancellationToken, Task<int>> WriteBytes(ReadOnlyMemory<byte> bytes) =>
        async (fs, ct) =>
        {
            await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
            return 0;
        };

    /// <summary>
    /// Streams content into a sibling temporary file, optionally flushes it to disk, and atomically
    /// replaces <paramref name="file"/>, or fails when it exists and <paramref name="overwrite"/> is off
    /// (cleaning up the temporary file on any failure).
    /// </summary>
    public static async Task<T> WriteStreamAsync<T>(
        string file,
        Func<FileStream, CancellationToken, Task<T>> write,
        bool flushToDisk = false,
        bool overwrite = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(file);
        ArgumentNullException.ThrowIfNull(write);
        cancellationToken.ThrowIfCancellationRequested();
        var parent = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        var temp = $"{file}.{Guid.NewGuid():D}.tmp";
        try
        {
            T result;
            var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 65536, useAsync: true);
            await using (fs.ConfigureAwait(false))
            {
                result = await write(fs, cancellationToken).ConfigureAwait(false);
                if (flushToDisk)
                    fs.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (overwrite) File.Move(temp, file, overwrite: true);
            else MoveNew(temp, file);
            return result;
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
                // Preserve the original failure when temp cleanup fails.
            }
            throw;
        }
    }

    /// <summary>Moves a file to a path that is free; throws <see cref="IOException"/>, changing nothing, when it is taken.</summary>
    public static void MoveNew(string source, string target)
    {
        // Only CreateNew takes a name in one step; a move that does not overwrite looks first on Unix.
        new FileStream(target, FileMode.CreateNew, FileAccess.Write).Dispose();
        try
        {
            File.Move(source, target, overwrite: true);
        }
        catch
        {
            File.Delete(target);
            throw;
        }
    }
}

/// <summary>
/// Reads, atomically writes, and removes an Editor-owned file under <c>&lt;dir&gt;/.icicle/editor/&lt;name&gt;</c>.
/// </summary>
public sealed class ProjectEditorFile
{
    public ProjectEditorFile(string dir, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(dir);
        ArgumentException.ThrowIfNullOrEmpty(name);
        FilePath = Path.Combine(dir, ".icicle", "editor", name);
    }

    public string FilePath { get; }

    /// <summary>The file's UTF-8 text, or <see langword="null"/> when it does not exist yet.</summary>
    public async Task<string?> ReadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await File.ReadAllTextAsync(FilePath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Atomically writes <paramref name="text"/> as UTF-8 without BOM.</summary>
    public Task WriteAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return AtomicFile.WriteWholeAsync(FilePath, Encoding.UTF8.GetBytes(text), cancellationToken);
    }

    /// <summary>Deletes the file if it exists.</summary>
    public Task RemoveAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            File.Delete(FilePath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Already absent.
        }
        return Task.CompletedTask;
    }
}

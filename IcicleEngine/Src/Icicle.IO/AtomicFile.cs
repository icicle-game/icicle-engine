using System.Text;
using System.Text.RegularExpressions;

namespace Icicle.IO;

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
    public static async Task WriteWholeAsync(
        string file,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken = default,
        UnixFileMode? unixCreateMode = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(file);
        var parent = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        var temp = $"{file}.{Guid.NewGuid():D}.tmp";
        try
        {
            if (unixCreateMode is { } mode && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                    UnixCreateMode = mode,
                    PreallocationSize = bytes.Length,
                };
                await using var stream = new FileStream(temp, options);
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            }
            File.Move(temp, file, overwrite: true);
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

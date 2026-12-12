using System.Text;

namespace StratoTrace.Core;

/// <summary>
/// Saves small files so that a crash or power cut leaves the old contents or the new ones,
/// never a damaged file, and reads them back from the previous copy if one is damaged anyway.
/// </summary>
public static class DurableFile
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>The previous copy of <paramref name="path"/>, kept each time it is replaced.</summary>
    public static string BackupPath(string path) => path + ".bak";

    /// <summary>
    /// Writes <paramref name="contents"/> to a temporary file, makes sure it is on the disk, then
    /// swaps it in place of <paramref name="path"/>, keeping the old file as its backup.
    /// </summary>
    /// <remarks>
    /// Without the flush, Windows can record the swap before the new data reaches the disk; a power
    /// cut then leaves a file of the right length full of zero bytes.
    /// </remarks>
    public static void WriteAllText(string path, string contents)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(contents);

        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            var bytes = Utf8.GetBytes(contents);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(path))
        {
            File.Replace(temp, path, BackupPath(path), ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(temp, path);
        }
    }

    /// <summary>
    /// Reads and parses <paramref name="path"/>. If the file is there but can't be read or parsed,
    /// tries its backup instead. A missing file gives null without touching the backup, so deleting
    /// the file still resets it.
    /// </summary>
    /// <param name="parse">Turns the text into a value; it may throw, or return null, for bad text.</param>
    /// <param name="onUnreadable">Told about each copy that couldn't be used, and why.</param>
    public static T? Read<T>(string path, Func<string, T?> parse, Action<string, Exception?>? onUnreadable = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(parse);

        if (!File.Exists(path))
        {
            return null;
        }

        foreach (var candidate in new[] { path, BackupPath(path) })
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            try
            {
                if (parse(File.ReadAllText(candidate, Utf8)) is { } value)
                {
                    return value;
                }

                onUnreadable?.Invoke(candidate, null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                onUnreadable?.Invoke(candidate, ex);
            }
        }

        return null;
    }
}

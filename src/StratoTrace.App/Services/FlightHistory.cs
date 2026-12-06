using System.IO;
using StratoTrace.Core;
using StratoTrace.Export;

namespace StratoTrace.App.Services;

/// <summary>The per-flight CSV logs kept by <see cref="FlightSessionLogger"/>, read back at startup.</summary>
public static class FlightHistory
{
    public static string Directory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "StratoTrace",
        "flights");

    /// <summary>
    /// Reads every saved flight log. A sonde heard in several sessions has several files; they are
    /// returned together and merged by serial when restored.
    /// </summary>
    /// <param name="notBefore">Frames older than this are skipped (the map was cleared then).</param>
    public static IReadOnlyList<SondeTelemetry> Load(DateTimeOffset? notBefore)
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return [];
        }

        var frames = new List<SondeTelemetry>();
        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "*.csv"))
        {
            // Skip whole files last written before the map was cleared without opening them.
            if (notBefore is { } cutoff && File.GetLastWriteTimeUtc(path) < cutoff.UtcDateTime)
            {
                continue;
            }

            try
            {
                frames.AddRange(CsvReader.Read(path)
                    .Where(frame => notBefore is not { } limit || frame.Timestamp >= limit));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Serilog.Log.Warning(ex, "Could not read saved flight {Path}", path);
            }
        }

        return frames;
    }
}

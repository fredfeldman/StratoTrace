using System.Collections.Concurrent;
using System.IO;
using StratoTrace.Export;

namespace StratoTrace.App.Services;

/// <summary>Appends every accepted telemetry frame to one CSV file per sonde flight.</summary>
public sealed class FlightSessionLogger : IDisposable
{
    private readonly string _directory;
    private readonly ConcurrentDictionary<string, StreamWriter> _writers = new(StringComparer.OrdinalIgnoreCase);
    private readonly SondeTrackService _tracks;
    private int _disposed;

    public FlightSessionLogger(SondeTrackService tracks)
    {
        _tracks = tracks;
        _directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "StratoTrace",
            "flights");
        _tracks.TrackUpdated += OnTrackUpdated;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _tracks.TrackUpdated -= OnTrackUpdated;
        foreach (var writer in _writers.Values)
        {
            writer.Dispose();
        }

        _writers.Clear();
    }

    private void OnTrackUpdated(object? sender, TrackUpdatedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            var writer = _writers.GetOrAdd(e.Track.SerialNumber, CreateWriter);
            lock (writer)
            {
                writer.WriteLine(CsvWriter.FormatLine(e.Telemetry));
                writer.Flush();
            }
        }
        catch
        {
            // Session logging must never interrupt live decoding.
        }
    }

    private StreamWriter CreateWriter(string serialNumber)
    {
        Directory.CreateDirectory(_directory);
        var safeSerial = string.Concat(serialNumber.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
        var path = Path.Combine(_directory, $"{safeSerial}_{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv");
        var writer = new StreamWriter(path, append: false);
        writer.WriteLine(CsvWriter.Header);
        return writer;
    }
}
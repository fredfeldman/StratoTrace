using System.Collections.Concurrent;
using StratoTrace.Core;

namespace StratoTrace.App.Services;

public sealed class TrackUpdatedEventArgs(FlightTrack track, SondeTelemetry telemetry) : EventArgs
{
    public FlightTrack Track { get; } = track;

    public SondeTelemetry Telemetry { get; } = telemetry;
}

/// <summary>
/// Central store of decoded flights. The Decode tab publishes here; the map, exporters and
/// uploaders subscribe, so telemetry is not owned by whichever tab happens to be open.
/// </summary>
public sealed class SondeTrackService
{
    private readonly ConcurrentDictionary<string, FlightTrack> _tracks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised for every accepted frame, on the publishing thread.</summary>
    public event EventHandler<TrackUpdatedEventArgs>? TrackUpdated;

    /// <summary>Raised the first time a serial is seen.</summary>
    public event EventHandler<FlightTrack>? TrackAdded;

    /// <summary>
    /// Raised once flights saved by an earlier session have been loaded. They do not raise
    /// <see cref="TrackAdded"/> or <see cref="TrackUpdated"/>: nothing new was received, so the
    /// session log and uploaders must not see them again.
    /// </summary>
    public event EventHandler<IReadOnlyList<FlightTrack>>? TracksRestored;

    public IReadOnlyCollection<FlightTrack> Tracks => [.. _tracks.Values];

    public FlightTrack? Find(string serialNumber) =>
        _tracks.TryGetValue(serialNumber, out var track) ? track : null;

    public void Publish(SondeTelemetry telemetry)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        if (!telemetry.HasValidPosition)
        {
            return;
        }

        var isNew = false;
        var track = _tracks.GetOrAdd(telemetry.SerialNumber, serial =>
        {
            isNew = true;
            return new FlightTrack(serial, telemetry.Type);
        });

        if (isNew)
        {
            TrackAdded?.Invoke(this, track);
        }

        if (track.Add(telemetry))
        {
            TrackUpdated?.Invoke(this, new TrackUpdatedEventArgs(track, telemetry));
        }
    }

    /// <summary>
    /// Adds flights from earlier sessions, one per serial. A serial already heard in this session
    /// is left alone, so a reload can never rewind a live flight.
    /// </summary>
    public IReadOnlyList<FlightTrack> Restore(IEnumerable<SondeTelemetry> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);

        var restored = new List<FlightTrack>();
        foreach (var flight in frames
                     .Where(frame => frame.HasValidPosition)
                     .GroupBy(frame => frame.SerialNumber, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = flight.OrderBy(frame => frame.Timestamp).ToList();
            var track = new FlightTrack(ordered[0].SerialNumber, ordered[^1].Type);
            foreach (var frame in ordered)
            {
                track.Add(frame);
            }

            if (track.PointCount > 0 && _tracks.TryAdd(track.SerialNumber, track))
            {
                restored.Add(track);
            }
        }

        if (restored.Count > 0)
        {
            TracksRestored?.Invoke(this, restored);
        }

        return restored;
    }

    public void Clear() => _tracks.Clear();
}

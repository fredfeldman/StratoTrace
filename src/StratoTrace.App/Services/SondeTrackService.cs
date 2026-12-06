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

    public void Clear() => _tracks.Clear();
}

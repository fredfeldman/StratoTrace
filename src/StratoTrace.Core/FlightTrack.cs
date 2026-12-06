namespace StratoTrace.Core;

/// <summary>One recorded position along a flight.</summary>
public readonly record struct TrackPoint(
    double Latitude,
    double Longitude,
    double AltitudeMeters,
    double VerticalVelocity,
    DateTimeOffset Timestamp);

public enum FlightPhase
{
    Unknown,
    Ascent,
    Burst,
    Descent,
    Landed,
}

/// <summary>
/// The accumulated path of one sonde, keyed by serial. Points are appended as frames decode,
/// and flight phase is derived from the climb rate rather than being reported by the sonde.
/// </summary>
public sealed class FlightTrack
{
    // A sonde drifts a long way; a burst is a sustained sign change, not a single noisy frame.
    private const int PhaseConfirmationFrames = 3;

    private readonly List<TrackPoint> _points = [];
    private readonly Lock _gate = new();

    private int _descentFrames;
    private int _ascentFrames;
    private int _stationaryFrames;

    public FlightTrack(string serialNumber, SondeType type)
    {
        SerialNumber = serialNumber;
        Type = type;
        FirstSeen = DateTimeOffset.UtcNow;
    }

    public string SerialNumber { get; }

    public SondeType Type { get; }

    /// <summary>When the first frame was received; a flight reloaded from disk keeps its original time.</summary>
    public DateTimeOffset FirstSeen { get; private set; }

    /// <summary>When the latest frame was received.</summary>
    public DateTimeOffset LastSeen { get; private set; }

    public SondeTelemetry? Latest { get; private set; }

    /// <summary>Only heard from a replayed recording so far; one live frame clears it.</summary>
    public bool IsReplay { get; private set; }

    public FlightPhase Phase { get; private set; } = FlightPhase.Unknown;

    public double MaxAltitudeMeters { get; private set; }

    /// <summary>Altitude at which the balloon burst, once a sustained descent has been seen.</summary>
    public double? BurstAltitudeMeters { get; private set; }

    public int PointCount
    {
        get
        {
            lock (_gate)
            {
                return _points.Count;
            }
        }
    }

    public IReadOnlyList<TrackPoint> Snapshot()
    {
        lock (_gate)
        {
            return [.. _points];
        }
    }

    /// <summary>Appends a frame. Returns false when the frame adds nothing new.</summary>
    public bool Add(SondeTelemetry telemetry)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        if (!telemetry.HasValidPosition)
        {
            return false;
        }

        lock (_gate)
        {
            // Decoders can repeat a frame; keep the track monotonic in time.
            if (_points.Count > 0 && telemetry.Timestamp <= _points[^1].Timestamp)
            {
                return false;
            }

            if (_points.Count == 0)
            {
                FirstSeen = telemetry.ReceivedAt;
                IsReplay = telemetry.IsReplayed;
            }
            else if (!telemetry.IsReplayed)
            {
                IsReplay = false;
            }

            _points.Add(new TrackPoint(
                telemetry.Latitude,
                telemetry.Longitude,
                telemetry.AltitudeMeters,
                telemetry.VerticalVelocity,
                telemetry.Timestamp));

            // State is updated under the same lock: two decoders can deliver the same serial
            // concurrently, and Latest/phase must stay consistent with the point list.
            Latest = telemetry;
            LastSeen = telemetry.ReceivedAt;

            if (telemetry.AltitudeMeters > MaxAltitudeMeters)
            {
                MaxAltitudeMeters = telemetry.AltitudeMeters;
            }

            UpdatePhase(telemetry);
        }

        return true;
    }

    private void UpdatePhase(SondeTelemetry telemetry)
    {
        var velocity = telemetry.VerticalVelocity;

        if (velocity < -1)
        {
            _descentFrames++;
            _ascentFrames = 0;
            _stationaryFrames = 0;
        }
        else if (velocity > 1)
        {
            _ascentFrames++;
            _descentFrames = 0;
            _stationaryFrames = 0;
        }
        else
        {
            _stationaryFrames++;
            _descentFrames = 0;
            _ascentFrames = 0;
        }

        if (_ascentFrames >= PhaseConfirmationFrames)
        {
            Phase = FlightPhase.Ascent;
            return;
        }

        if (_descentFrames >= PhaseConfirmationFrames)
        {
            Phase = Phase switch
            {
                // Only a confirmed climb turning into a confirmed descent is a burst we witnessed.
                FlightPhase.Ascent => FlightPhase.Burst,
                // First heard while already coming down: the burst happened out of earshot, so its
                // altitude is unknown and must not be reported as the first altitude we heard.
                _ => FlightPhase.Descent,
            };

            if (Phase == FlightPhase.Burst)
            {
                BurstAltitudeMeters = MaxAltitudeMeters;
            }

            return;
        }

        // Landed: a descending sonde that has stopped moving vertically. This is checked on its own
        // counter, not inside the descent branch, which by definition requires vertical motion.
        // No altitude threshold: launch sites and landing ground can be well above sea level.
        if (_stationaryFrames >= PhaseConfirmationFrames &&
            Phase is FlightPhase.Burst or FlightPhase.Descent or FlightPhase.Landed)
        {
            Phase = FlightPhase.Landed;
        }
    }
}

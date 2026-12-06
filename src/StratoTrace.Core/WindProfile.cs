namespace StratoTrace.Core;

/// <summary>
/// Wind measured in one altitude band, in metres per second.
/// East/north components rather than speed/bearing, so they can be averaged and integrated.
/// </summary>
public readonly record struct WindSample(double AltitudeMeters, double EastMs, double NorthMs)
{
    public double SpeedMs => Math.Sqrt((EastMs * EastMs) + (NorthMs * NorthMs));

    /// <summary>Meteorological bearing the wind is blowing *towards*, in degrees.</summary>
    public double BearingDegrees
    {
        get
        {
            var bearing = Math.Atan2(EastMs, NorthMs) * 180.0 / Math.PI;
            return bearing < 0 ? bearing + 360 : bearing;
        }
    }
}

/// <summary>
/// A wind profile built from a balloon's own track. A radiosonde flight is itself a wind
/// sounding: the payload drifts with the air, so its horizontal motion measures the wind at
/// each altitude it passes through.
/// </summary>
public sealed class WindProfile
{
    private readonly List<WindSample> _samples;

    private WindProfile(List<WindSample> samples) => _samples = samples;

    public IReadOnlyList<WindSample> Samples => _samples;

    public bool IsEmpty => _samples.Count == 0;

    /// <param name="bandMeters">Altitude bucket size; wind is averaged within each band.</param>
    public static WindProfile FromTrack(IReadOnlyList<TrackPoint> points, double bandMeters = 500)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bandMeters);

        var bands = new Dictionary<int, (double East, double North, int Count)>();

        for (var i = 1; i < points.Count; i++)
        {
            var previous = points[i - 1];
            var current = points[i];

            var seconds = (current.Timestamp - previous.Timestamp).TotalSeconds;
            if (seconds is <= 0 or > 60)
            {
                continue;
            }

            var (east, north) = GeoMath.OffsetMeters(
                previous.Latitude, previous.Longitude, current.Latitude, current.Longitude);

            var band = (int)(((previous.AltitudeMeters + current.AltitudeMeters) / 2) / bandMeters);
            var existing = bands.GetValueOrDefault(band);

            bands[band] = (
                existing.East + (east / seconds),
                existing.North + (north / seconds),
                existing.Count + 1);
        }

        var samples = bands
            .Where(entry => entry.Value.Count > 0)
            .Select(entry => new WindSample(
                (entry.Key + 0.5) * bandMeters,
                entry.Value.East / entry.Value.Count,
                entry.Value.North / entry.Value.Count))
            .OrderBy(sample => sample.AltitudeMeters)
            .ToList();

        return new WindProfile(samples);
    }

    /// <summary>Wind at an altitude, linearly interpolated and clamped to the measured range.</summary>
    public WindSample At(double altitudeMeters)
    {
        if (_samples.Count == 0)
        {
            return new WindSample(altitudeMeters, 0, 0);
        }

        if (altitudeMeters <= _samples[0].AltitudeMeters)
        {
            return _samples[0];
        }

        if (altitudeMeters >= _samples[^1].AltitudeMeters)
        {
            return _samples[^1];
        }

        for (var i = 1; i < _samples.Count; i++)
        {
            if (altitudeMeters > _samples[i].AltitudeMeters)
            {
                continue;
            }

            var lower = _samples[i - 1];
            var upper = _samples[i];
            var span = upper.AltitudeMeters - lower.AltitudeMeters;
            var t = span > 0 ? (altitudeMeters - lower.AltitudeMeters) / span : 0;

            return new WindSample(
                altitudeMeters,
                lower.EastMs + ((upper.EastMs - lower.EastMs) * t),
                lower.NorthMs + ((upper.NorthMs - lower.NorthMs) * t));
        }

        return _samples[^1];
    }
}

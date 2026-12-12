namespace StratoTrace.Core;

/// <summary>The farthest a sonde has been received from the station.</summary>
public sealed record ReceptionRecord(
    double DistanceMeters,
    string SerialNumber,
    DateTimeOffset Timestamp,
    double Latitude,
    double Longitude,
    double AltitudeMeters);

/// <summary>
/// Keeps the station's best reception distance. Fed the saved flight logs at startup and then each
/// live frame, so it covers every flight heard from this station.
/// </summary>
public sealed class ReceptionRange
{
    /// <summary>
    /// Farther than a sonde can be heard: at 40 km up the radio horizon is about 715 km, plus the
    /// station's own. A frame beyond this has a bad position and must not become the record.
    /// </summary>
    public const double MaxPlausibleMeters = 1_000_000;

    private readonly object _gate = new();
    private ReceptionRecord? _best;

    public ReceptionRange(double stationLatitude, double stationLongitude)
    {
        StationLatitude = stationLatitude;
        StationLongitude = stationLongitude;
    }

    public double StationLatitude { get; }

    public double StationLongitude { get; }

    public ReceptionRecord? Best
    {
        get
        {
            lock (_gate)
            {
                return _best;
            }
        }
    }

    /// <summary>Counts the frame if it was received live from a real position. True if it set a new record.</summary>
    public bool Consider(SondeTelemetry frame)
    {
        if (frame.IsReplayed || !frame.HasValidPosition)
        {
            return false;
        }

        return Consider(frame.SerialNumber, frame.Latitude, frame.Longitude, frame.AltitudeMeters, frame.Timestamp);
    }

    /// <summary>Counts a position received live. True if it set a new record.</summary>
    public bool Consider(
        string serialNumber, double latitude, double longitude, double altitudeMeters, DateTimeOffset timestamp)
    {
        if (latitude is < -90 or > 90 || longitude is < -180 or > 180 || (latitude == 0 && longitude == 0))
        {
            return false;
        }

        var distance = GeoMath.DistanceMeters(StationLatitude, StationLongitude, latitude, longitude);
        if (distance > MaxPlausibleMeters)
        {
            return false;
        }

        lock (_gate)
        {
            if (_best is not null && distance <= _best.DistanceMeters)
            {
                return false;
            }

            _best = new ReceptionRecord(distance, serialNumber, timestamp, latitude, longitude, altitudeMeters);
            return true;
        }
    }

    public void ConsiderAll(IEnumerable<SondeTelemetry> frames)
    {
        foreach (var frame in frames)
        {
            Consider(frame);
        }
    }

    /// <summary>
    /// The points of a circle of <paramref name="radiusMeters"/> around a position, following the
    /// Earth's curve, closed (the last point repeats the first).
    /// </summary>
    public static IReadOnlyList<(double Latitude, double Longitude)> Circle(
        double latitude, double longitude, double radiusMeters, int segments = 180)
    {
        var points = new List<(double, double)>(segments + 1);
        var angular = radiusMeters / GeoMath.EarthRadiusMeters;
        var lat1 = latitude * Math.PI / 180.0;
        var lon1 = longitude * Math.PI / 180.0;

        for (var i = 0; i <= segments; i++)
        {
            var bearing = 2 * Math.PI * (i % segments) / segments;
            var lat2 = Math.Asin((Math.Sin(lat1) * Math.Cos(angular)) +
                                 (Math.Cos(lat1) * Math.Sin(angular) * Math.Cos(bearing)));
            var lon2 = lon1 + Math.Atan2(
                Math.Sin(bearing) * Math.Sin(angular) * Math.Cos(lat1),
                Math.Cos(angular) - (Math.Sin(lat1) * Math.Sin(lat2)));
            points.Add((lat2 * 180.0 / Math.PI, GeoMath.NormalizeLongitude(lon2 * 180.0 / Math.PI)));
        }

        return points;
    }
}

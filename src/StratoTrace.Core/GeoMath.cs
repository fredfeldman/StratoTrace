namespace StratoTrace.Core;

/// <summary>Geodesy helpers accurate enough over the tens of kilometres a sonde flight covers.</summary>
public static class GeoMath
{
    public const double EarthRadiusMeters = 6_371_000;

    /// <summary>Normalises a longitude to the range [-180, 180).</summary>
    public static double NormalizeLongitude(double longitude)
    {
        if (!double.IsFinite(longitude))
        {
            return longitude;
        }

        var wrapped = (longitude + 180.0) % 360.0;
        if (wrapped < 0)
        {
            wrapped += 360.0;
        }

        return wrapped - 180.0;
    }

    /// <summary>
    /// Shortest signed longitude difference from one longitude to another, in [-180, 180).
    /// Crossing the antimeridian gives a small delta rather than one close to 360 degrees.
    /// </summary>
    public static double LongitudeDelta(double fromLongitude, double toLongitude) =>
        NormalizeLongitude(toLongitude - fromLongitude);

    /// <summary>East/north offset in metres between two positions, using a local flat approximation.</summary>
    public static (double East, double North) OffsetMeters(
        double fromLatitude, double fromLongitude, double toLatitude, double toLongitude)
    {
        var meanLatitude = (fromLatitude + toLatitude) / 2 * Math.PI / 180.0;

        var north = (toLatitude - fromLatitude) * Math.PI / 180.0 * EarthRadiusMeters;
        var east = LongitudeDelta(fromLongitude, toLongitude) * Math.PI / 180.0 * EarthRadiusMeters * Math.Cos(meanLatitude);

        return (east, north);
    }

    /// <summary>Moves a position by an east/north offset in metres.</summary>
    public static (double Latitude, double Longitude) Offset(
        double latitude, double longitude, double eastMeters, double northMeters)
    {
        var newLatitude = latitude + (northMeters / EarthRadiusMeters * 180.0 / Math.PI);
        var cosLatitude = Math.Cos(latitude * Math.PI / 180.0);

        // Guard against the singularity at the poles.
        var newLongitude = Math.Abs(cosLatitude) < 1e-9
            ? longitude
            : longitude + (eastMeters / (EarthRadiusMeters * cosLatitude) * 180.0 / Math.PI);

        return (newLatitude, NormalizeLongitude(newLongitude));
    }

    /// <summary>Great-circle distance in metres.</summary>
    public static double DistanceMeters(
        double fromLatitude, double fromLongitude, double toLatitude, double toLongitude)
    {
        var lat1 = fromLatitude * Math.PI / 180.0;
        var lat2 = toLatitude * Math.PI / 180.0;
        var deltaLat = (toLatitude - fromLatitude) * Math.PI / 180.0;
        var deltaLon = LongitudeDelta(fromLongitude, toLongitude) * Math.PI / 180.0;

        var a = (Math.Sin(deltaLat / 2) * Math.Sin(deltaLat / 2)) +
                (Math.Cos(lat1) * Math.Cos(lat2) * Math.Sin(deltaLon / 2) * Math.Sin(deltaLon / 2));

        // Rounding can push the haversine term fractionally outside [0, 1] for near-antipodal
        // points, which would make the square roots below return NaN.
        a = Math.Clamp(a, 0.0, 1.0);

        return EarthRadiusMeters * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    /// <summary>Initial bearing in degrees from one position to another.</summary>
    public static double BearingDegrees(
        double fromLatitude, double fromLongitude, double toLatitude, double toLongitude)
    {
        var lat1 = fromLatitude * Math.PI / 180.0;
        var lat2 = toLatitude * Math.PI / 180.0;
        var deltaLon = LongitudeDelta(fromLongitude, toLongitude) * Math.PI / 180.0;

        var y = Math.Sin(deltaLon) * Math.Cos(lat2);
        var x = (Math.Cos(lat1) * Math.Sin(lat2)) - (Math.Sin(lat1) * Math.Cos(lat2) * Math.Cos(deltaLon));

        var bearing = Math.Atan2(y, x) * 180.0 / Math.PI;
        return bearing < 0 ? bearing + 360 : bearing;
    }

    /// <summary>
    /// Ratio of air density at an altitude to sea level, from the ISA troposphere/stratosphere
    /// model. A parachute's descent rate scales with the inverse square root of this.
    /// </summary>
    public static double DensityRatio(double altitudeMeters)
    {
        if (altitudeMeters < 11_000)
        {
            var temperature = 288.15 - (0.0065 * altitudeMeters);
            return Math.Pow(temperature / 288.15, 4.2559);
        }

        // Isothermal layer above the tropopause.
        var atTropopause = Math.Pow(216.65 / 288.15, 4.2559);
        return atTropopause * Math.Exp(-(altitudeMeters - 11_000) / 6_341.6);
    }
}

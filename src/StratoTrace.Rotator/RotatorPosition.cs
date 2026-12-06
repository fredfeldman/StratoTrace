using StratoTrace.Core;

namespace StratoTrace.Rotator;

public readonly record struct RotatorPosition(double AzimuthDegrees, double ElevationDegrees);

public static class RotatorGeometry
{
    public static RotatorPosition FromReceiverToSonde(
        double receiverLatitude,
        double receiverLongitude,
        double receiverAltitudeMeters,
        double sondeLatitude,
        double sondeLongitude,
        double sondeAltitudeMeters)
    {
        // Same look angles the app displays, so the antenna points where the screen says.
        var look = GeoMath.GetLookAngles(
            receiverLatitude, receiverLongitude, receiverAltitudeMeters,
            sondeLatitude, sondeLongitude, sondeAltitudeMeters);

        return new RotatorPosition(look.AzimuthDegrees, Math.Clamp(look.ElevationDegrees, -90, 90));
    }
}

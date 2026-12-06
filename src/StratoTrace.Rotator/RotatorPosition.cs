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
        var azimuth = StratoTrace.Core.GeoMath.BearingDegrees(
            receiverLatitude, receiverLongitude, sondeLatitude, sondeLongitude);
        var groundDistance = StratoTrace.Core.GeoMath.DistanceMeters(
            receiverLatitude, receiverLongitude, sondeLatitude, sondeLongitude);
        var elevation = Math.Atan2(
                sondeAltitudeMeters - receiverAltitudeMeters,
                Math.Max(groundDistance, 1)) * 180 / Math.PI;

        return new RotatorPosition(azimuth, Math.Clamp(elevation, -90, 90));
    }
}
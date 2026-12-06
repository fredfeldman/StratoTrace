namespace StratoTrace.Rotator;

public readonly record struct RotatorLimits(
    double MinimumAzimuth = 0,
    double MaximumAzimuth = 360,
    double MinimumElevation = 0,
    double MaximumElevation = 90)
{
    /// <summary>
    /// Full azimuth and elevation range. Use this rather than <c>new RotatorLimits()</c>, which for a
    /// struct is <c>default</c> (all zeros) and does not apply the parameter defaults.
    /// </summary>
    public static RotatorLimits FullRange { get; } = new(0, 360, 0, 90);

    public RotatorPosition Clamp(RotatorPosition position) => new(
        Math.Clamp(position.AzimuthDegrees, MinimumAzimuth, MaximumAzimuth),
        Math.Clamp(position.ElevationDegrees, MinimumElevation, MaximumElevation));
}
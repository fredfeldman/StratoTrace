using System.Globalization;

namespace StratoTrace.Core.Tests;

public class UnitsAndLookAnglesTests
{
    public UnitsAndLookAnglesTests()
    {
        // Formatting follows the current culture; pin it so separators are predictable.
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    }

    [Theory]
    [InlineData(Quantity.Altitude, 10_000, UnitSystem.Imperial, 32_808.4)]
    [InlineData(Quantity.Distance, 1609.344, UnitSystem.Imperial, 1)]
    [InlineData(Quantity.Distance, 12_500, UnitSystem.Metric, 12.5)]
    [InlineData(Quantity.GroundSpeed, 10, UnitSystem.Metric, 36)]
    [InlineData(Quantity.GroundSpeed, 10, UnitSystem.Imperial, 22.369)]
    [InlineData(Quantity.ClimbRate, 5, UnitSystem.Imperial, 984.25)]
    [InlineData(Quantity.Temperature, -40, UnitSystem.Imperial, -40)]
    [InlineData(Quantity.Temperature, 20, UnitSystem.Imperial, 68)]
    public void Convert_GivesTheDisplayUnit(Quantity quantity, double si, UnitSystem system, double expected)
    {
        Assert.Equal(expected, Units.Convert(quantity, si, system), 2);
    }

    [Theory]
    [InlineData(Quantity.Altitude, 10_578, UnitSystem.Metric, "10,578 m")]
    [InlineData(Quantity.Altitude, 10_578, UnitSystem.Imperial, "34,705 ft")]
    [InlineData(Quantity.ClimbRate, 5.06, UnitSystem.Metric, "+5.1 m/s")]
    [InlineData(Quantity.ClimbRate, -5, UnitSystem.Imperial, "-984 ft/min")]
    [InlineData(Quantity.Temperature, -40.2, UnitSystem.Metric, "-40.2°C")]
    [InlineData(Quantity.Distance, 45_200, UnitSystem.Metric, "45.2 km")]
    [InlineData(Quantity.Distance, 450, UnitSystem.Metric, "450 m")]
    [InlineData(Quantity.Distance, 300, UnitSystem.Imperial, "984 ft")]
    public void Format_AddsTheUnit(Quantity quantity, double si, UnitSystem system, string expected)
    {
        Assert.Equal(expected, Units.Format(quantity, si, system));
    }

    [Fact]
    public void Format_Bare_KeepsDistancesInTheHeaderUnit()
    {
        // A grid column headed "Dist (km)" must not switch to metres for a close sonde.
        Assert.Equal("0.5", Units.Format(Quantity.Distance, 450, UnitSystem.Metric, withUnit: false));
    }

    [Fact]
    public void LookAngles_DirectlyOverhead_IsNinetyDegrees()
    {
        var look = GeoMath.GetLookAngles(33.1, -96.7, 200, 33.1, -96.7, 10_200);

        Assert.Equal(90, look.ElevationDegrees, 3);
        Assert.Equal(0, look.GroundDistanceMeters, 3);
        Assert.Equal(10_000, look.SlantRangeMeters, 1);
    }

    [Fact]
    public void LookAngles_DueEast_HasAzimuthNinety()
    {
        var look = GeoMath.GetLookAngles(0, 0, 0, 0, 1, 10_000);

        Assert.Equal(90, look.AzimuthDegrees, 1);
        Assert.InRange(look.GroundDistanceMeters, 111_150, 111_250);
    }

    [Fact]
    public void LookAngles_AllowForTheEarthsCurvature()
    {
        // 100 km north at 10 km altitude: a flat-earth estimate gives atan(10/100) = 5.71 deg,
        // but the ground has curved away ~785 m by then, lowering it to about 5.26 deg.
        var target = GeoMath.Offset(33.0, -96.0, 0, 100_000);
        var look = GeoMath.GetLookAngles(33.0, -96.0, 0, target.Latitude, target.Longitude, 10_000);

        Assert.Equal(0, look.AzimuthDegrees, 0);
        Assert.InRange(look.ElevationDegrees, 5.15, 5.35);
        Assert.True(look.SlantRangeMeters > look.GroundDistanceMeters);
    }

    [Fact]
    public void LookAngles_BeyondTheHorizon_IsNegative()
    {
        // A sonde on the ground 50 km away is below the horizon of a ground-level receiver.
        var target = GeoMath.Offset(33.0, -96.0, 50_000, 0);
        var look = GeoMath.GetLookAngles(33.0, -96.0, 0, target.Latitude, target.Longitude, 0);

        Assert.True(look.ElevationDegrees < 0);
    }
}

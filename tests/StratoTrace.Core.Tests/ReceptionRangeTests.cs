namespace StratoTrace.Core.Tests;

public class ReceptionRangeTests
{
    // A station near Dallas, as a fixed reference.
    private const double StationLat = 32.9;
    private const double StationLon = -97.0;

    private static SondeTelemetry Frame(double lat, double lon, string serial = "S1", bool replayed = false) => new()
    {
        Type = SondeType.Rs41,
        SerialNumber = serial,
        FrameNumber = 1,
        Timestamp = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero),
        Latitude = lat,
        Longitude = lon,
        AltitudeMeters = 20_000,
        IsReplayed = replayed,
    };

    [Fact]
    public void KeepsTheFarthestFrame()
    {
        var range = new ReceptionRange(StationLat, StationLon);

        Assert.True(range.Consider(Frame(33.0, -97.0, "NEAR")));
        Assert.True(range.Consider(Frame(34.0, -97.0, "FAR")));
        Assert.False(range.Consider(Frame(33.5, -97.0, "MIDDLE")));

        Assert.Equal("FAR", range.Best!.SerialNumber);
        Assert.Equal(GeoMath.DistanceMeters(StationLat, StationLon, 34.0, -97.0), range.Best.DistanceMeters, 3);
    }

    [Fact]
    public void ReplaysNeverCount()
    {
        var range = new ReceptionRange(StationLat, StationLon);

        Assert.False(range.Consider(Frame(35.0, -97.0, replayed: true)));
        Assert.Null(range.Best);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(95, -97)]
    [InlineData(-10, -97)] // about 4,800 km away: a corrupt position, not a record
    public void ImpossiblePositionsNeverCount(double lat, double lon)
    {
        var range = new ReceptionRange(StationLat, StationLon);

        Assert.False(range.Consider(Frame(lat, lon)));
        Assert.Null(range.Best);
    }

    [Fact]
    public void CircleIsClosedAndEveryPointIsAtTheRadius()
    {
        const double radius = 250_000;
        var circle = ReceptionRange.Circle(StationLat, StationLon, radius, segments: 36);

        Assert.Equal(37, circle.Count);
        Assert.Equal(circle[0], circle[^1]);
        foreach (var (lat, lon) in circle)
        {
            Assert.Equal(radius, GeoMath.DistanceMeters(StationLat, StationLon, lat, lon), 1);
        }

        // The first point is due north.
        Assert.True(circle[0].Latitude > StationLat);
        Assert.Equal(StationLon, circle[0].Longitude, 6);
    }
}

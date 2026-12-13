using StratoTrace.Core;

namespace StratoTrace.Decoders.Tests;

/// <summary>Placeholder serials, and the serial and date given to iMet-4 frames, which carry neither.</summary>
public class SondeIdentityTests
{
    [Theory]
    [InlineData("""{ "type": "DFM", "frame": 1, "id": "DFM-xxxxxxxx", "datetime": "2026-12-12T12:00:00Z", "lat": 32.9, "lon": -97.0, "alt": 1000 }""")]
    [InlineData("""{ "type": "M10", "frame": 1, "id": "M10-000-0-00000", "datetime": "2026-12-12T12:00:00Z", "lat": 32.9, "lon": -97.0, "alt": 1000 }""")]
    public void PlaceholderSerial_IsNotTracked(string line)
    {
        Assert.False(SondeJsonParser.TryParse(line, out var telemetry));
        Assert.Null(telemetry);
    }

    [Theory]
    [InlineData("DFM-19012345")]
    [InlineData("M10-002-2-12345")]
    [InlineData("S1720982")]
    [InlineData("IMET-0A1B2C3D")]
    public void RealSerial_IsNotAPlaceholder(string serial) =>
        Assert.False(SondeJsonParser.IsPlaceholderSerial(serial));

    private const string Imet4Line =
        """{ "type": "IMET", "frame": 600, "id": "iMet", "datetime": "12:10:00Z", "lat": 32.9, "lon": -97.0, "alt": 2000, "freq": 403010 }""";

    [Fact]
    public void Imet4Frame_GetsASerialFromItsPowerOnTimeAndChannel()
    {
        Assert.True(SondeJsonParser.TryParse(Imet4Line, out var telemetry));

        Assert.Equal(SondeType.Imet4, telemetry!.Type);
        Assert.Matches("^IMET-[0-9A-F]{8}$", telemetry.SerialNumber);
    }

    [Fact]
    public void Imet4Serial_IsTheSameForEveryFrameOfOneSonde()
    {
        var start = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

        var first = SondeJsonParser.Imet4Serial(start.AddSeconds(10), 10, 403_010);
        var later = SondeJsonParser.Imet4Serial(start.AddSeconds(900), 900, 403_012);

        Assert.Equal(first, later);
    }

    [Fact]
    public void Imet4Serial_DiffersForASondeSwitchedOnAtAnotherTimeOrOnAnotherChannel()
    {
        var start = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        var serial = SondeJsonParser.Imet4Serial(start, 0, 403_010);

        Assert.NotEqual(serial, SondeJsonParser.Imet4Serial(start.AddMinutes(5), 0, 403_010));
        Assert.NotEqual(serial, SondeJsonParser.Imet4Serial(start, 0, 404_500));
    }

    [Theory]
    [InlineData("2026-12-12T12:00:00Z", "12:10:00Z", "2026-12-12T12:10:00Z")]
    [InlineData("2026-12-13T00:00:30Z", "23:59:50Z", "2026-12-12T23:59:50Z")]
    [InlineData("2026-12-12T23:59:50Z", "00:00:05Z", "2026-12-13T00:00:05Z")]
    public void TimeOfDayOnly_IsDatedNearestNow(string now, string value, string expected)
    {
        var parsed = SondeJsonParser.ParseTimestamp(value, null, DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), parsed);
    }

    [Fact]
    public void Imet4Serial_MatchesRadiosondeAutoRx()
    {
        // auto_rx's imet_unique_id hashes "2026-12-06T11:59:50Z" + "403.000 MHz" + "SONDE":
        // switched on 10 frames before 12:00:00, on 403.04 MHz rounded to the 100 kHz iMet step.
        var serial = SondeJsonParser.Imet4Serial(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero), 10, 403_040);

        Assert.Equal("IMET-ED707EBB", serial);
    }

    [Fact]
    public void GpsTime_IsKeptAsSentAlongsideTheUtcTime()
    {
        const string line = """{ "type": "RS41", "frame": 5, "id": "S1720982", "datetime": "2026-12-06T12:00:18.250Z", "ref_datetime": "GPS", "lat": 32.9, "lon": -97.0, "alt": 1000 }""";

        Assert.True(SondeJsonParser.TryParse(line, out var telemetry));

        Assert.Equal(new DateTimeOffset(2026, 12, 6, 12, 0, 0, 250, TimeSpan.Zero), telemetry!.Timestamp);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 12, 0, 18, 250, TimeSpan.Zero), telemetry.ReportedTimestamp);
        Assert.Equal("GPS", telemetry.TimeReference);
        Assert.False(telemetry.TimeFromReceiverClock);
    }

    [Theory]
    [InlineData("""{ "type": "RS41", "frame": 5, "id": "S1720982", "lat": 32.9, "lon": -97.0, "alt": 1000 }""")]
    [InlineData("""{ "type": "RS41", "frame": 5, "id": "S1720982", "datetime": "garbage", "lat": 32.9, "lon": -97.0, "alt": 1000 }""")]
    public void NoReadableTime_IsMarkedAsTheReceiverClock(string line)
    {
        Assert.True(SondeJsonParser.TryParse(line, out var telemetry));

        Assert.True(telemetry!.TimeFromReceiverClock);
    }

    [Fact]
    public void PositionReference_IsRead()
    {
        const string line = """{ "type": "RS41", "frame": 5, "id": "S1720982", "datetime": "2026-12-06T12:00:18Z", "ref_position": "GPS", "lat": 32.9, "lon": -97.0, "alt": 1000 }""";

        Assert.True(SondeJsonParser.TryParse(line, out var telemetry));

        Assert.Equal("GPS", telemetry!.PositionReference);
    }
}

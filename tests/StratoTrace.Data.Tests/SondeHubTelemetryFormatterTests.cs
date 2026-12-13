using StratoTrace.Core;
using StratoTrace.Data.SondeHub;

namespace StratoTrace.Data.Tests;

public class SondeHubTelemetryFormatterTests
{
    private static readonly DateTimeOffset Heard = new(2026, 12, 6, 12, 0, 5, TimeSpan.Zero);

    private static readonly SondeHubStation Station = new()
    {
        SoftwareName = "StratoTrace",
        SoftwareVersion = "1.0.0",
        Callsign = "N0CALL",
        Position = (33.1, -96.7, 180),
        Antenna = "Dipole",
        TestMode = false,
    };

    private static SondeTelemetry Frame(
        SondeType type = SondeType.Rs41, string serial = "S1720982", string? subtype = "RS41-SG") => new()
    {
        Type = type,
        SerialNumber = serial,
        Subtype = subtype,
        FrameNumber = 4321,
        Timestamp = Heard.AddSeconds(-2),
        ReceivedAt = Heard,
        Latitude = 33.2,
        Longitude = -96.5,
        AltitudeMeters = 10_578,
        HorizontalVelocity = 12.5,
        VerticalVelocity = 5.1,
        Heading = 270,
        SatelliteCount = 9,
        TemperatureCelsius = -40.2,
        RelativeHumidity = 12,
        PressureHpa = 250,
        BatteryVolts = 2.9,
        BurstKillSeconds = 30_000,
        TransmitFrequencyMhz = 404.8,
    };

    [Fact]
    public void Rs41Frame_HasEveryRequiredField()
    {
        var json = SondeHubTelemetryFormatter.Format(Frame(), Station, 404.8004, out var rejection);

        Assert.Null(rejection);
        Assert.NotNull(json);
        Assert.Equal("StratoTrace", (string?)json["software_name"]);
        Assert.Equal("1.0.0", (string?)json["software_version"]);
        Assert.Equal("N0CALL", (string?)json["uploader_callsign"]);
        Assert.Equal("Vaisala", (string?)json["manufacturer"]);
        Assert.Equal("RS41", (string?)json["type"]);
        Assert.Equal("RS41-SG", (string?)json["subtype"]);
        Assert.Equal("S1720982", (string?)json["serial"]);
        Assert.Equal(4321, (long?)json["frame"]);
        Assert.Equal("2026-12-06T12:00:03.000000Z", (string?)json["datetime"]);
        Assert.Equal("2026-12-06T12:00:05.000000Z", (string?)json["time_received"]);
        Assert.Equal(10_578, (double?)json["alt"]);
        Assert.Equal(9, (int?)json["sats"]);
        Assert.Equal(404.8004, (double?)json["frequency"]);
        Assert.Equal(404.8, (double?)json["tx_frequency"]);
        Assert.Equal(30_000, (int?)json["burst_timer"]);
        Assert.Equal("[33.1,-96.7,180]", json["uploader_position"]!.ToJsonString());
        Assert.Null(json["dev"]);
    }

    [Fact]
    public void TestMode_MarksTheFrameAsDevelopmentData()
    {
        var json = SondeHubTelemetryFormatter.Format(Frame(), Station with { TestMode = true }, null, out _);

        Assert.NotNull(json!["dev"]);
    }

    [Fact]
    public void NoStationPosition_OmitsIt()
    {
        var json = SondeHubTelemetryFormatter.Format(Frame(), Station with { Position = null }, null, out _);

        Assert.Null(json!["uploader_position"]);
    }

    [Theory]
    [InlineData(SondeType.Dfm09, "DFM-19012345", "Graw", "DFM", "19012345")]
    [InlineData(SondeType.M10, "M10-002-2-12345", "Meteomodem", "M10", "002-2-12345")]
    [InlineData(SondeType.M20, "M20-104-1-01234", "Meteomodem", "M20", "104-1-01234")]
    [InlineData(SondeType.Imet54, "IMET5-55067621", "Intermet Systems", "iMet-54", "55067621")]
    [InlineData(SondeType.MeiseiIms100, "IMS100-12345", "Meisei", "iMS-100", "12345")]
    [InlineData(SondeType.Lms6, "LMS6-123456", "Lockheed Martin", "LMS6-403", "123456")]
    [InlineData(SondeType.Mrz, "MRZ-5-12345", "Meteo-Radiy", "MRZ", "5-12345")]
    public void PrefixedSerials_AreSplitTheWaySondeHubExpects(
        SondeType type, string id, string manufacturer, string sondeHubType, string serial)
    {
        var json = SondeHubTelemetryFormatter.Format(Frame(type, id, subtype: null), Station, null, out var rejection);

        Assert.Null(rejection);
        Assert.Equal(manufacturer, (string?)json!["manufacturer"]);
        Assert.Equal(sondeHubType, (string?)json["type"]);
        Assert.Equal(serial, (string?)json["serial"]);
    }

    [Fact]
    public void DfmAndMeteomodem_UseTheFrameTimeAsFrameNumber()
    {
        var frame = Frame(SondeType.Dfm17, "DFM-21012345", subtype: "0xB:DFM17");

        var json = SondeHubTelemetryFormatter.Format(frame, Station, null, out _);

        Assert.Equal(frame.Timestamp.ToUnixTimeSeconds(), (long?)json!["frame"]);
        Assert.Equal("DFM17", (string?)json["subtype"]);
    }

    [Theory]
    [InlineData(SondeType.Dfm09, "DFM-xxxxxxxx")]
    [InlineData(SondeType.M20, "M20-000-0-00000")]
    [InlineData(SondeType.Windsond, "W123")]
    public void UnknownSerialsOrTypes_AreHeldBack(SondeType type, string id)
    {
        var json = SondeHubTelemetryFormatter.Format(Frame(type, id, subtype: null), Station, null, out var rejection);

        Assert.Null(json);
        Assert.NotNull(rejection);
    }

    [Fact]
    public void EncryptedSonde_IsHeldBack()
    {
        var json = SondeHubTelemetryFormatter.Format(Frame() with { IsEncrypted = true }, Station, null, out var rejection);

        Assert.Null(json);
        Assert.Contains("encrypted", rejection);
    }

    [Fact]
    public void NoFix_IsHeldBack()
    {
        Assert.Null(SondeHubTelemetryFormatter.Format(Frame() with { Latitude = 0, Longitude = 0 }, Station, null, out _));
        Assert.Null(SondeHubTelemetryFormatter.Format(Frame() with { AltitudeMeters = 0 }, Station, null, out _));
        Assert.Null(SondeHubTelemetryFormatter.Format(Frame() with { SatelliteCount = 3 }, Station, null, out _));
    }

    [Fact]
    public void OldFrame_FromAReplayedRecording_IsHeldBack()
    {
        // The reference capture was recorded in 2022; replaying it today must not reach SondeHub.
        var frame = Frame() with { Timestamp = new DateTimeOffset(2022, 2, 15, 13, 23, 20, TimeSpan.Zero) };

        var json = SondeHubTelemetryFormatter.Format(frame, Station, null, out var rejection);

        Assert.Null(json);
        Assert.Contains("replayed", rejection);
    }

    [Fact]
    public void ImplausibleSensorValues_AreLeftOut()
    {
        var frame = Frame() with { TemperatureCelsius = -273.15, RelativeHumidity = -1, PressureHpa = 0, SatelliteCount = 0 };

        var json = SondeHubTelemetryFormatter.Format(frame, Station, null, out _);

        Assert.Null(json!["temp"]);
        Assert.Null(json["humidity"]);
        Assert.Null(json["pressure"]);
        Assert.Null(json["sats"]);
    }

    [Fact]
    public void Listener_WithoutPosition_SendsNull()
    {
        var json = SondeHubTelemetryFormatter.FormatListener(Station with { Position = null, ContactEmail = "a@b.c" });

        Assert.Equal("N0CALL", (string?)json["uploader_callsign"]);
        Assert.Null(json["uploader_position"]);
        Assert.Equal("a@b.c", (string?)json["uploader_contact_email"]);
        Assert.False((bool?)json["mobile"]);
    }

    [Fact]
    public void GpsTime_IsUploadedAsSentWithItsLabel()
    {
        // The parser converted 12:00:21 GPS to 12:00:03 UTC; SondeHub wants the GPS time.
        var frame = Frame() with
        {
            ReportedTimestamp = Heard.AddSeconds(16),
            TimeReference = "GPS",
        };

        var json = SondeHubTelemetryFormatter.Format(frame, Station, null, out _);

        Assert.Equal("2026-12-06T12:00:21.000000Z", (string?)json!["datetime"]);
        Assert.Equal("GPS", (string?)json["ref_datetime"]);
    }

    [Fact]
    public void NoTimeLabel_SendsNoRefDatetime()
    {
        var json = SondeHubTelemetryFormatter.Format(Frame(), Station, null, out _);

        Assert.Null(json!["ref_datetime"]);
    }

    [Fact]
    public void DfmFrameNumber_ComesFromTheTimeAsSent()
    {
        var frame = Frame(SondeType.Dfm09, "DFM-19012345", null) with { ReportedTimestamp = Heard.AddSeconds(16) };

        var json = SondeHubTelemetryFormatter.Format(frame, Station, null, out _);

        Assert.Equal(Heard.AddSeconds(16).ToUnixTimeSeconds(), (long?)json!["frame"]);
    }

    [Fact]
    public void FrameTimedByThePcClock_IsNotUploaded()
    {
        var json = SondeHubTelemetryFormatter.Format(Frame() with { TimeFromReceiverClock = true }, Station, null, out var rejection);

        Assert.Null(json);
        Assert.NotNull(rejection);
    }

    [Fact]
    public void StationPosition_IsRoundedToAboutAMetre()
    {
        var station = Station with { Position = (33.123456789, -96.987654321, 180.456) };

        var frame = SondeHubTelemetryFormatter.Format(Frame(), station, null, out _);
        var listener = SondeHubTelemetryFormatter.FormatListener(station);

        Assert.Equal("[33.12346,-96.98765,180.5]", frame!["uploader_position"]!.ToJsonString());
        Assert.Equal("[33.12346,-96.98765,180.5]", listener["uploader_position"]!.ToJsonString());
    }

    [Theory]
    [InlineData("0xA:DFM09", "DFM09")]
    [InlineData("0xC:DFM09P", "DFM09P")]
    [InlineData("0x6:DFM06", "DFM06")]
    [InlineData("0xD:DFM17P", null)]
    [InlineData("0xA", null)]
    [InlineData(null, null)]
    public void DfmModel_IsSentOnlyWhenTheDecoderNamesOneSondeHubKnows(string? reported, string? expected)
    {
        var json = SondeHubTelemetryFormatter.Format(Frame(SondeType.Dfm09, "DFM-19012345", reported), Station, null, out _);

        Assert.Equal(expected, (string?)json!["subtype"]);
    }

    [Fact]
    public void PositionReference_IsPassedOnWhenTheDecoderGivesOne()
    {
        var with = SondeHubTelemetryFormatter.Format(Frame() with { PositionReference = "GPS" }, Station, null, out _);
        var without = SondeHubTelemetryFormatter.Format(Frame(), Station, null, out _);

        Assert.Equal("GPS", (string?)with!["ref_position"]);
        Assert.Null(without!["ref_position"]);
    }
}

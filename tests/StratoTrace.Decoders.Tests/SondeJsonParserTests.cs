using StratoTrace.Core;
using StratoTrace.Decoders;

namespace StratoTrace.Decoders.Tests;

public class SondeJsonParserTests
{
    // Captured from the fprintf format string in rs1729 demod/mod/rs41mod.c.
    private const string RealRs41Line =
        """
        { "type": "RS41", "frame": 5622, "id": "V3921070", "datetime": "2026-08-18T09:42:10.535Z", "lat": 52.37194, "lon": 13.51028, "alt": 12345.67891, "vel_h": 8.54321, "heading": 92.30000, "vel_v": -5.12345, "sats": 9, "bt": 21600, "batt": 2.85, "temp": -54.3, "humidity": 12.7, "pressure": 189.45, "subtype": "RS41-SG", "freq": 404500, "ref_datetime": "UTC", "ref_position": "GPS" }
        """;

    [Fact]
    public void ParsesEveryFieldOfARealRs41Frame()
    {
        Assert.True(SondeJsonParser.TryParse(RealRs41Line, out var telemetry));
        Assert.NotNull(telemetry);

        Assert.Equal(SondeType.Rs41, telemetry.Type);
        Assert.Equal("V3921070", telemetry.SerialNumber);
        Assert.Equal(5622, telemetry.FrameNumber);
        Assert.Equal(52.37194, telemetry.Latitude, 5);
        Assert.Equal(13.51028, telemetry.Longitude, 5);
        Assert.Equal(12345.67891, telemetry.AltitudeMeters, 5);
        Assert.Equal(8.54321, telemetry.HorizontalVelocity, 5);
        Assert.Equal(-5.12345, telemetry.VerticalVelocity, 5);
        Assert.Equal(92.3, telemetry.Heading, 3);
        Assert.Equal(9, telemetry.SatelliteCount);
        Assert.Equal(21600, telemetry.BurstKillSeconds);
        Assert.Equal(2.85, telemetry.BatteryVolts);
        Assert.Equal(-54.3, telemetry.TemperatureCelsius);
        Assert.Equal(12.7, telemetry.RelativeHumidity);
        Assert.Equal(189.45, telemetry.PressureHpa);
        Assert.Equal("RS41-SG", telemetry.Subtype);
        Assert.Equal(404500, telemetry.FrequencyKhz);
        Assert.False(telemetry.IsEncrypted);
        Assert.True(telemetry.HasValidPosition);
    }

    [Fact]
    public void ParsesTheGpsTimestampAsUtc()
    {
        Assert.True(SondeJsonParser.TryParse(RealRs41Line, out var telemetry));

        Assert.Equal(
            new DateTimeOffset(2026, 8, 18, 9, 42, 10, 535, TimeSpan.Zero),
            telemetry!.Timestamp);
    }

    [Fact]
    public void TxFrequencyTakesPrecedenceOverTheConfiguredFrequency()
    {
        const string line =
            """
            { "type": "RS41", "frame": 1, "id": "V1", "lat": 1.0, "lon": 2.0, "alt": 3.0, "freq": 403000, "tx_frequency": 404500 }
            """;

        Assert.True(SondeJsonParser.TryParse(line, out var telemetry));
        Assert.Equal(404500, telemetry!.FrequencyKhz);
        Assert.Equal(404.5, telemetry.TransmitFrequencyMhz);
    }

    [Fact]
    public void ConfiguredFrequencyAlone_IsNotReportedAsTheTransmitFrequency()
    {
        // Without tx_frequency, "freq" is only the --jsn_cfq channel echoed back.
        Assert.True(SondeJsonParser.TryParse(RealRs41Line, out var telemetry));
        Assert.Equal(404500, telemetry!.FrequencyKhz);
        Assert.Null(telemetry.TransmitFrequencyMhz);
    }

    [Fact]
    public void GpsReferencedDatetime_IsCorrectedToUtcByTheLeapSeconds()
    {
        // rs41mod labels its regular GPS-subframe time "GPS" (GPS week/TOW, no leap seconds).
        const string line =
            """
            { "type": "RS41", "frame": 1, "id": "V1", "datetime": "2026-08-18T09:42:28.535Z", "lat": 1.0, "lon": 2.0, "alt": 3.0, "ref_datetime": "GPS" }
            """;

        Assert.True(SondeJsonParser.TryParse(line, out var telemetry));
        Assert.Equal(
            new DateTimeOffset(2026, 8, 18, 9, 42, 10, 535, TimeSpan.Zero),
            telemetry!.Timestamp);
    }

    [Theory]
    [InlineData("UTC")]
    [InlineData(null)]
    public void UtcOrUnlabelledDatetime_IsNotShifted(string? reference)
    {
        var refField = reference is null ? string.Empty : $", \"ref_datetime\": \"{reference}\"";
        var line =
            $$"""{ "type": "M10", "frame": 1, "id": "ME1", "datetime": "2026-08-18T09:42:10.535Z", "lat": 1.0, "lon": 2.0, "alt": 3.0{{refField}} }""";

        Assert.True(SondeJsonParser.TryParse(line, out var telemetry));
        Assert.Equal(
            new DateTimeOffset(2026, 8, 18, 9, 42, 10, 535, TimeSpan.Zero),
            telemetry!.Timestamp);
    }

    [Theory]
    [InlineData("""{ "type": "RS41", "frame": 1, "lat": 1.0, "lon": 2.0, "alt": 3.0 }""")]
    [InlineData("""{ "type": "RS41", "frame": 1, "id": "", "lat": 1.0, "lon": 2.0, "alt": 3.0 }""")]
    [InlineData("""{ "type": "RS41", "frame": 1, "id": "  ", "lat": 1.0, "lon": 2.0, "alt": 3.0 }""")]
    [InlineData("""{ "type": "RS41", "frame": 1, "id": null, "lat": 1.0, "lon": 2.0, "alt": 3.0 }""")]
    public void FrameWithoutASerial_IsRejectedRatherThanMergedIntoAPlaceholder(string line)
    {
        Assert.False(SondeJsonParser.TryParse(line, out var telemetry));
        Assert.Null(telemetry);
    }

    [Fact]
    public void RecognisesAnEncryptedSgmFrame()
    {
        const string line =
            """
            { "type": "RS41", "frame": 1, "id": "V1", "lat": 1.0, "lon": 2.0, "alt": 3.0, "subtype": "RS41-SGM", "encrypted": true }
            """;

        Assert.True(SondeJsonParser.TryParse(line, out var telemetry));
        Assert.True(telemetry!.IsEncrypted);
        Assert.Equal(SondeType.Rs41, telemetry.Type);
    }

    [Fact]
    public void OptionalPtuFields_AreNullWhenAbsent()
    {
        const string line =
            """
            { "type": "RS41", "frame": 1, "id": "V1", "lat": 1.0, "lon": 2.0, "alt": 3.0 }
            """;

        Assert.True(SondeJsonParser.TryParse(line, out var telemetry));
        Assert.Null(telemetry!.TemperatureCelsius);
        Assert.Null(telemetry.RelativeHumidity);
        Assert.Null(telemetry.PressureHpa);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[DBG] rs41: sync")]
    [InlineData("{ this is not json")]
    [InlineData("not json at all")]
    public void NonTelemetryOutput_IsIgnoredWithoutThrowing(string line)
    {
        Assert.False(SondeJsonParser.TryParse(line, out var telemetry));
        Assert.Null(telemetry);
    }

    [Fact]
    public void FrameWithoutAPosition_IsRejected()
    {
        const string line = """{ "type": "RS41", "frame": 1, "id": "V1" }""";

        Assert.False(SondeJsonParser.TryParse(line, out _));
    }

    [Theory]
    [InlineData("RS41", "RS41-SG", SondeType.Rs41)]
    [InlineData("RS92", null, SondeType.Rs92)]
    [InlineData("DFM", "DFM-09", SondeType.Dfm09)]
    [InlineData("DFM", "DFM-17", SondeType.Dfm17)]
    [InlineData("M10", "M10", SondeType.M10)]
    [InlineData("M20", "M20", SondeType.M20)]
    [InlineData("IMET", "IMET4", SondeType.Imet4)]
    [InlineData("IMS100", null, SondeType.MeiseiIms100)]
    [InlineData("LMS6", null, SondeType.Lms6)]
    [InlineData("SOMETHING", null, SondeType.Unknown)]
    // Real decoder output, where the subtype is not family-prefixed.
    [InlineData("DFM", "0xA:DFM09", SondeType.Dfm09)]
    [InlineData("DFM", "0xB:DFM17", SondeType.Dfm17)]
    [InlineData("DFM", "0xA", SondeType.Dfm09)]
    [InlineData("M10", "0x9F", SondeType.M10)]
    [InlineData("M20", "0x20", SondeType.M20)]
    [InlineData("LMS", "LMSX-403", SondeType.Lms6)]
    [InlineData("LMS", "MK2A", SondeType.Lms6)]
    [InlineData("IMET5", "IMET50", SondeType.Imet54)]
    [InlineData("IMET5", "IMET54", SondeType.Imet54)]
    [InlineData("MEISEI", "IMS100", SondeType.MeiseiIms100)]
    [InlineData("MEISEI", "RS11G", SondeType.MeiseiRs11g)]
    [InlineData("RS41", "RS41-SGM", SondeType.Rs41)]
    [InlineData(null, "RS41-SG", SondeType.Rs41)]
    public void MapsDecoderTypeStringsToSondeTypes(string? type, string? subtype, SondeType expected) =>
        Assert.Equal(expected, SondeJsonParser.ParseType(type, subtype));

    [Fact]
    public void ZeroIslandPosition_IsNotTreatedAsValid()
    {
        const string line =
            """
            { "type": "RS41", "frame": 1, "id": "V1", "lat": 0.0, "lon": 0.0, "alt": 0.0 }
            """;

        Assert.True(SondeJsonParser.TryParse(line, out var telemetry));
        Assert.False(telemetry!.HasValidPosition);
    }
}

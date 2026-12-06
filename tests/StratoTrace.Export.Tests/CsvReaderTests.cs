using StratoTrace.Core;
using StratoTrace.Export;

namespace StratoTrace.Export.Tests;

public class CsvReaderTests
{
    private static SondeTelemetry Frame(int second, string serial = "S1720982", string? subtype = "RS41-SG") => new()
    {
        Type = SondeType.Rs41,
        SerialNumber = serial,
        FrameNumber = 3400 + second,
        Timestamp = new DateTimeOffset(2026, 8, 18, 12, 0, second, TimeSpan.Zero),
        Latitude = 50.79350,
        Longitude = -0.89499,
        AltitudeMeters = 10_299.3,
        VerticalVelocity = -5.25,
        HorizontalVelocity = 8.5,
        Heading = 92.3,
        SatelliteCount = 9,
        TemperatureCelsius = -54.3,
        RelativeHumidity = null,
        PressureHpa = 189.45,
        BatteryVolts = 2.85,
        FrequencyKhz = 405_800,
        Subtype = subtype,
    };

    private static async Task<IReadOnlyList<SondeTelemetry>> RoundTrip(params SondeTelemetry[] frames)
    {
        using var stream = new MemoryStream();
        await CsvWriter.WriteAsync(stream, frames);
        stream.Position = 0;
        return CsvReader.Read(new StreamReader(stream));
    }

    [Fact]
    public async Task WhatTheWriterWrites_ReadsBackTheSame()
    {
        var original = Frame(1);

        var read = Assert.Single(await RoundTrip(original));

        Assert.Equal(original.Timestamp, read.Timestamp);
        Assert.Equal(original.SerialNumber, read.SerialNumber);
        Assert.Equal(original.Type, read.Type);
        Assert.Equal(original.FrameNumber, read.FrameNumber);
        Assert.Equal(original.Latitude, read.Latitude, 6);
        Assert.Equal(original.Longitude, read.Longitude, 6);
        Assert.Equal(original.AltitudeMeters, read.AltitudeMeters, 1);
        Assert.Equal(original.VerticalVelocity, read.VerticalVelocity, 2);
        Assert.Equal(original.SatelliteCount, read.SatelliteCount);
        Assert.Equal(original.TemperatureCelsius, read.TemperatureCelsius);
        Assert.Null(read.RelativeHumidity);
        Assert.Equal(original.FrequencyKhz, read.FrequencyKhz);
        Assert.Equal("RS41-SG", read.Subtype);
    }

    [Fact]
    public async Task ReceptionTime_IsTakenFromTheSondeTime()
    {
        // The log has no reception time; a reloaded flight must not look as if it was just heard.
        var read = Assert.Single(await RoundTrip(Frame(1)));

        Assert.Equal(read.Timestamp, read.ReceivedAt);
    }

    [Fact]
    public async Task QuotedFields_KeepTheirCommas()
    {
        var read = Assert.Single(await RoundTrip(Frame(1, subtype: "RS41, \"SGM\"")));

        Assert.Equal("RS41, \"SGM\"", read.Subtype);
    }

    [Fact]
    public void BrokenAndHalfWrittenLines_AreSkipped()
    {
        var csv = CsvWriter.Header + "\n" +
                  CsvWriter.FormatLine(Frame(1)) + "\n" +
                  "not,a,frame\n" +
                  CsvWriter.FormatLine(Frame(2))[..20] + "\n";

        var frames = CsvReader.Read(new StringReader(csv));

        Assert.Single(frames);
    }

    [Fact]
    public void AFileWithoutTheExpectedHeader_GivesNothing()
    {
        Assert.Empty(CsvReader.Read(new StringReader("a,b,c\n1,2,3\n")));
        Assert.Empty(CsvReader.Read(new StringReader(string.Empty)));
    }
}

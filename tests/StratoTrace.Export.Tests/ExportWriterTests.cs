using System.Globalization;
using System.Xml.Linq;
using StratoTrace.Core;
using StratoTrace.Export;

namespace StratoTrace.Export.Tests;

public class ExportWriterTests
{
    private static SondeTelemetry Frame(
        int second,
        double latitude,
        double longitude,
        double altitude,
        double? temperature = -54.3,
        string serial = "S1720982") => new()
        {
            Type = SondeType.Rs41,
            SerialNumber = serial,
            FrameNumber = 3400 + second,
            Timestamp = new DateTimeOffset(2026, 8, 18, 12, 0, second, TimeSpan.Zero),
            Latitude = latitude,
            Longitude = longitude,
            AltitudeMeters = altitude,
            VerticalVelocity = 5.25,
            HorizontalVelocity = 8.5,
            Heading = 92.3,
            SatelliteCount = 9,
            TemperatureCelsius = temperature,
            RelativeHumidity = 43.2,
            PressureHpa = 189.45,
            BatteryVolts = 2.85,
            FrequencyKhz = 405_800,
            Subtype = "RS41-SG",
        };

    private static FlightTrack BuildTrack()
    {
        var track = new FlightTrack("S1720982", SondeType.Rs41);
        track.Add(Frame(1, 50.79350, 0.89499, 10_299.3));
        track.Add(Frame(2, 50.78000, 0.95000, 11_000.5));
        track.Add(Frame(3, 50.76000, 1.05000, 12_500.9));
        return track;
    }

    [Fact]
    public async Task KmlUsesLongitudeLatitudeAltitudeOrder()
    {
        using var stream = new MemoryStream();
        await KmlWriter.WriteAsync(stream, BuildTrack());
        stream.Position = 0;

        var document = XDocument.Load(stream);
        XNamespace kml = "http://www.opengis.net/kml/2.2";

        var coordinates = document.Descendants(kml + "LineString")
            .Single()
            .Element(kml + "coordinates")!
            .Value;

        var first = coordinates.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
        var parts = first.Split(',');

        // KML is longitude first; getting this backwards puts the flight in the wrong hemisphere.
        Assert.Equal(0.894990, double.Parse(parts[0], CultureInfo.InvariantCulture), 5);
        Assert.Equal(50.793500, double.Parse(parts[1], CultureInfo.InvariantCulture), 5);
        Assert.Equal(10_299.3, double.Parse(parts[2], CultureInfo.InvariantCulture), 1);
    }

    [Fact]
    public async Task KmlIsWellFormedAndCarriesFlightMetadata()
    {
        using var stream = new MemoryStream();
        await KmlWriter.WriteAsync(stream, BuildTrack());
        stream.Position = 0;

        var document = XDocument.Load(stream);
        XNamespace kml = "http://www.opengis.net/kml/2.2";

        Assert.Equal(kml + "kml", document.Root!.Name);
        Assert.Contains("S1720982", document.Descendants(kml + "name").Select(e => e.Value));

        // Start and end markers plus the path itself.
        Assert.Equal(3, document.Descendants(kml + "Placemark").Count());
    }

    [Fact]
    public async Task GpxPutsLatitudeAndLongitudeInAttributes()
    {
        using var stream = new MemoryStream();
        await GpxWriter.WriteAsync(stream, BuildTrack());
        stream.Position = 0;

        var document = XDocument.Load(stream);
        XNamespace gpx = "http://www.topografix.com/GPX/1/1";

        var points = document.Descendants(gpx + "trkpt").ToList();
        Assert.Equal(3, points.Count);

        Assert.Equal(
            50.793500,
            double.Parse(points[0].Attribute("lat")!.Value, CultureInfo.InvariantCulture),
            5);
        Assert.Equal(
            0.894990,
            double.Parse(points[0].Attribute("lon")!.Value, CultureInfo.InvariantCulture),
            5);
        Assert.Equal(
            10_299.3,
            double.Parse(points[0].Element(gpx + "ele")!.Value, CultureInfo.InvariantCulture),
            1);
    }

    [Fact]
    public async Task GpxTimestampsAreIso8601Utc()
    {
        using var stream = new MemoryStream();
        await GpxWriter.WriteAsync(stream, BuildTrack());
        stream.Position = 0;

        var document = XDocument.Load(stream);
        XNamespace gpx = "http://www.topografix.com/GPX/1/1";

        var time = document.Descendants(gpx + "trkpt").First().Element(gpx + "time")!.Value;

        Assert.EndsWith("Z", time, StringComparison.Ordinal);
        Assert.True(DateTimeOffset.TryParse(
            time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _));
    }

    [Fact]
    public async Task CsvIncludesHeaderAndOneRowPerFrame()
    {
        var frames = new[] { Frame(1, 50.79, 0.89, 10_000), Frame(2, 50.78, 0.95, 11_000) };

        using var stream = new MemoryStream();
        await CsvWriter.WriteAsync(stream, frames);

        var text = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(3, lines.Length);
        Assert.StartsWith("timestamp_utc,serial,type,frame", lines[0], StringComparison.Ordinal);
        Assert.Contains("S1720982", lines[1], StringComparison.Ordinal);
        Assert.Contains("50.790000", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task CsvLeavesMissingPtuFieldsEmptyRatherThanZero()
    {
        var frames = new[] { Frame(1, 50.79, 0.89, 10_000, temperature: null) };

        using var stream = new MemoryStream();
        await CsvWriter.WriteAsync(stream, frames);

        var line = System.Text.Encoding.UTF8.GetString(stream.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)[1];

        var columns = line.Split(',');

        // A missing temperature must not be reported as 0 degrees.
        Assert.Equal(string.Empty, columns[11]);
    }

    [Fact]
    public async Task CsvEscapesSeparatorsInTextFields()
    {
        var frames = new[] { Frame(1, 50.79, 0.89, 10_000, serial: "A,B\"C") };

        using var stream = new MemoryStream();
        await CsvWriter.WriteAsync(stream, frames);

        var line = System.Text.Encoding.UTF8.GetString(stream.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)[1];

        Assert.Contains("\"A,B\"\"C\"", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CsvQuotesFieldsContainingACarriageReturn()
    {
        var frames = new[] { Frame(1, 50.79, 0.89, 10_000, serial: "A\rB") };

        using var stream = new MemoryStream();
        await CsvWriter.WriteAsync(stream, frames);

        var text = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        Assert.Contains("\"A\rB\"", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    public async Task OutputIsCultureInvariant(string culture)
    {
        var original = Thread.CurrentThread.CurrentCulture;

        try
        {
            // A comma decimal separator would corrupt both CSV columns and KML coordinates.
            Thread.CurrentThread.CurrentCulture = new CultureInfo(culture);

            using var kml = new MemoryStream();
            await KmlWriter.WriteAsync(kml, BuildTrack());
            var kmlText = System.Text.Encoding.UTF8.GetString(kml.ToArray());

            Assert.Contains("0.894990,50.793500", kmlText, StringComparison.Ordinal);
            Assert.Matches(@"Max altitude: [0-9,]+ m", kmlText);

            using var csv = new MemoryStream();
            await CsvWriter.WriteAsync(csv, [Frame(1, 50.79, 0.89, 10_000)]);
            var csvText = System.Text.Encoding.UTF8.GetString(csv.ToArray());

            Assert.Contains("50.790000", csvText, StringComparison.Ordinal);
            Assert.DoesNotContain("50,790000", csvText, StringComparison.Ordinal);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = original;
        }
    }

    [Fact]
    public async Task AnEmptyTrackStillProducesValidFiles()
    {
        var empty = new FlightTrack("EMPTY", SondeType.Rs41);

        using var kml = new MemoryStream();
        await KmlWriter.WriteAsync(kml, empty);
        kml.Position = 0;
        Assert.NotNull(XDocument.Load(kml).Root);

        using var gpx = new MemoryStream();
        await GpxWriter.WriteAsync(gpx, empty);
        gpx.Position = 0;
        Assert.NotNull(XDocument.Load(gpx).Root);
    }
}

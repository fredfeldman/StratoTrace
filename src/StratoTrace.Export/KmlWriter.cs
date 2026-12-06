using System.Globalization;
using System.Xml;
using StratoTrace.Core;

namespace StratoTrace.Export;

/// <summary>
/// Writes a flight as KML for Google Earth.
/// </summary>
public static class KmlWriter
{
    public static async Task WriteAsync(
        string path, FlightTrack track, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(track);

        await using var stream = File.Create(path);
        await WriteAsync(stream, track, cancellationToken).ConfigureAwait(false);
    }

    public static async Task WriteAsync(
        Stream stream, FlightTrack track, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(track);

        var settings = new XmlWriterSettings
        {
            Indent = true,
            Async = true,
            Encoding = new System.Text.UTF8Encoding(false),
        };

        var points = track.Snapshot();

        await using var writer = XmlWriter.Create(stream, settings);

        await writer.WriteStartDocumentAsync().ConfigureAwait(false);
        writer.WriteStartElement("kml", "http://www.opengis.net/kml/2.2");
        writer.WriteStartElement("Document");
        writer.WriteElementString("name", $"{track.SerialNumber} ({track.Type})");

        WriteLineStyle(writer);

        writer.WriteStartElement("Placemark");
        writer.WriteElementString("name", track.SerialNumber);
        writer.WriteElementString("description", BuildDescription(track));
        writer.WriteElementString("styleUrl", "#flightPath");

        writer.WriteStartElement("LineString");
        writer.WriteElementString("extrude", "0");
        writer.WriteElementString("tessellate", "1");
        writer.WriteElementString("altitudeMode", "absolute");

        // KML coordinates are longitude,latitude,altitude - not latitude first.
        var coordinates = string.Join(
            '\n',
            points.Select(point => string.Create(
                CultureInfo.InvariantCulture,
                $"{point.Longitude:F6},{point.Latitude:F6},{point.AltitudeMeters:F1}")));

        writer.WriteElementString("coordinates", coordinates);

        await writer.WriteEndElementAsync().ConfigureAwait(false); // LineString
        await writer.WriteEndElementAsync().ConfigureAwait(false); // Placemark

        if (points.Count > 0)
        {
            WritePoint(writer, "Launch/first fix", points[0]);
            WritePoint(writer, "Last fix", points[^1]);
        }

        await writer.WriteEndElementAsync().ConfigureAwait(false); // Document
        await writer.WriteEndElementAsync().ConfigureAwait(false); // kml
        await writer.WriteEndDocumentAsync().ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
    }

    private static void WriteLineStyle(XmlWriter writer)
    {
        writer.WriteStartElement("Style");
        writer.WriteAttributeString("id", "flightPath");
        writer.WriteStartElement("LineStyle");

        // KML colours are aabbggrr, not rrggbb.
        writer.WriteElementString("color", "ff1e78dc");
        writer.WriteElementString("width", "3");
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WritePoint(XmlWriter writer, string name, TrackPoint point)
    {
        writer.WriteStartElement("Placemark");
        writer.WriteElementString("name", name);
        writer.WriteStartElement("Point");
        writer.WriteElementString("altitudeMode", "absolute");
        writer.WriteElementString(
            "coordinates",
            string.Create(
                CultureInfo.InvariantCulture,
                $"{point.Longitude:F6},{point.Latitude:F6},{point.AltitudeMeters:F1}"));
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static string BuildDescription(FlightTrack track)
    {
        // Invariant culture: the KML must read the same whichever locale wrote it.
        var description = string.Create(
            CultureInfo.InvariantCulture,
            $"Type: {track.Type}\nPoints: {track.PointCount}\nMax altitude: {track.MaxAltitudeMeters:N0} m");

        if (track.BurstAltitudeMeters is { } burst)
        {
            description += string.Create(CultureInfo.InvariantCulture, $"\nBurst altitude: {burst:N0} m");
        }

        return description;
    }
}

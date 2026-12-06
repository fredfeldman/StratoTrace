using System.Globalization;
using System.Xml;
using StratoTrace.Core;

namespace StratoTrace.Export;

/// <summary>Writes a flight as GPX 1.1, which most mapping and GIS tools accept.</summary>
public static class GpxWriter
{
    private const string GpxNamespace = "http://www.topografix.com/GPX/1/1";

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

        await using var writer = XmlWriter.Create(stream, settings);

        await writer.WriteStartDocumentAsync().ConfigureAwait(false);
        writer.WriteStartElement("gpx", GpxNamespace);
        writer.WriteAttributeString("version", "1.1");
        writer.WriteAttributeString("creator", "StratoTrace");

        writer.WriteStartElement("metadata", GpxNamespace);
        writer.WriteElementString("name", GpxNamespace, track.SerialNumber);
        writer.WriteElementString(
            "time", GpxNamespace, track.FirstSeen.UtcDateTime.ToString("o", CultureInfo.InvariantCulture));
        writer.WriteEndElement();

        writer.WriteStartElement("trk", GpxNamespace);
        writer.WriteElementString("name", GpxNamespace, $"{track.SerialNumber} ({track.Type})");
        writer.WriteStartElement("trkseg", GpxNamespace);

        foreach (var point in track.Snapshot())
        {
            writer.WriteStartElement("trkpt", GpxNamespace);
            writer.WriteAttributeString("lat", point.Latitude.ToString("F6", CultureInfo.InvariantCulture));
            writer.WriteAttributeString("lon", point.Longitude.ToString("F6", CultureInfo.InvariantCulture));
            writer.WriteElementString(
                "ele", GpxNamespace, point.AltitudeMeters.ToString("F1", CultureInfo.InvariantCulture));
            writer.WriteElementString(
                "time", GpxNamespace, point.Timestamp.UtcDateTime.ToString("o", CultureInfo.InvariantCulture));
            writer.WriteEndElement();
        }

        await writer.WriteEndElementAsync().ConfigureAwait(false); // trkseg
        await writer.WriteEndElementAsync().ConfigureAwait(false); // trk
        await writer.WriteEndElementAsync().ConfigureAwait(false); // gpx
        await writer.WriteEndDocumentAsync().ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
    }
}

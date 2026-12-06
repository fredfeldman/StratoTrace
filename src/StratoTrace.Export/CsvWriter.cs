using System.Globalization;
using System.Text;
using StratoTrace.Core;

namespace StratoTrace.Export;

/// <summary>
/// Writes decoded frames as CSV. Unlike KML and GPX this keeps the full telemetry, including
/// PTU and satellite counts, so it is the format to use for analysis.
/// </summary>
public static class CsvWriter
{
    public const string Header =
        "timestamp_utc,serial,type,frame,latitude,longitude,altitude_m," +
        "vertical_velocity_ms,horizontal_velocity_ms,heading_deg,satellites," +
        "temperature_c,humidity_pct,pressure_hpa,battery_v,frequency_khz,subtype";

    public static async Task WriteAsync(
        string path, IEnumerable<SondeTelemetry> frames, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(frames);

        await using var stream = File.Create(path);
        await WriteAsync(stream, frames, cancellationToken).ConfigureAwait(false);
    }

    public static async Task WriteAsync(
        Stream stream, IEnumerable<SondeTelemetry> frames, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(frames);

        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteLineAsync(Header).ConfigureAwait(false);

        foreach (var frame in frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteLineAsync(FormatLine(frame)).ConfigureAwait(false);
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static string FormatLine(SondeTelemetry frame) => string.Join(',',
        frame.Timestamp.UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
        Escape(frame.SerialNumber),
        frame.Type,
        frame.FrameNumber.ToString(CultureInfo.InvariantCulture),
        frame.Latitude.ToString("F6", CultureInfo.InvariantCulture),
        frame.Longitude.ToString("F6", CultureInfo.InvariantCulture),
        frame.AltitudeMeters.ToString("F1", CultureInfo.InvariantCulture),
        frame.VerticalVelocity.ToString("F2", CultureInfo.InvariantCulture),
        frame.HorizontalVelocity.ToString("F2", CultureInfo.InvariantCulture),
        frame.Heading.ToString("F1", CultureInfo.InvariantCulture),
        frame.SatelliteCount.ToString(CultureInfo.InvariantCulture),
        Optional(frame.TemperatureCelsius, "F1"),
        Optional(frame.RelativeHumidity, "F1"),
        Optional(frame.PressureHpa, "F2"),
        Optional(frame.BatteryVolts, "F2"),
        frame.FrequencyKhz?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        Escape(frame.Subtype));

    private static string Optional(double? value, string format) =>
        value?.ToString(format, CultureInfo.InvariantCulture) ?? string.Empty;

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;
    }
}

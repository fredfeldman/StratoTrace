using System.Globalization;
using System.Text;
using StratoTrace.Core;

namespace StratoTrace.Export;

/// <summary>
/// Reads frames back from CSV written by <see cref="CsvWriter"/>, such as the per-flight session
/// logs. Columns are found by header name, and unreadable lines are skipped rather than failing
/// the whole file, since a log can end in a half-written line if the app was killed.
/// </summary>
public static class CsvReader
{
    public static IReadOnlyList<SondeTelemetry> Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        // The session logger may hold the file open for writing.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return Read(reader);
    }

    public static IReadOnlyList<SondeTelemetry> Read(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var header = reader.ReadLine();
        if (header is null)
        {
            return [];
        }

        var columns = SplitLine(header)
            .Select((name, index) => (name: name.Trim(), index))
            .GroupBy(column => column.name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().index, StringComparer.OrdinalIgnoreCase);

        if (!columns.ContainsKey("timestamp_utc") || !columns.ContainsKey("serial")
            || !columns.ContainsKey("latitude") || !columns.ContainsKey("longitude"))
        {
            return [];
        }

        var frames = new List<SondeTelemetry>();
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (TryParse(SplitLine(line), columns) is { } frame)
            {
                frames.Add(frame);
            }
        }

        return frames;
    }

    private static SondeTelemetry? TryParse(IReadOnlyList<string> fields, Dictionary<string, int> columns)
    {
        string? Field(string name) =>
            columns.TryGetValue(name, out var index) && index < fields.Count ? fields[index] : null;

        double? Number(string name) =>
            double.TryParse(Field(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

        int? Integer(string name) =>
            int.TryParse(Field(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

        if (!DateTimeOffset.TryParse(
                Field("timestamp_utc"),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var timestamp)
            || Field("serial") is not { Length: > 0 } serial
            || Number("latitude") is not { } latitude
            || Number("longitude") is not { } longitude)
        {
            return null;
        }

        var frame = new SondeTelemetry
        {
            Type = Enum.TryParse<SondeType>(Field("type"), ignoreCase: true, out var type) ? type : SondeType.Unknown,
            SerialNumber = serial,
            FrameNumber = Integer("frame") ?? 0,
            Timestamp = timestamp,
            Latitude = latitude,
            Longitude = longitude,
            AltitudeMeters = Number("altitude_m") ?? 0,
            VerticalVelocity = Number("vertical_velocity_ms") ?? 0,
            HorizontalVelocity = Number("horizontal_velocity_ms") ?? 0,
            Heading = Number("heading_deg") ?? 0,
            SatelliteCount = Integer("satellites") ?? 0,
            TemperatureCelsius = Number("temperature_c"),
            RelativeHumidity = Number("humidity_pct"),
            PressureHpa = Number("pressure_hpa"),
            BatteryVolts = Number("battery_v"),
            FrequencyKhz = Integer("frequency_khz"),
            Subtype = Field("subtype") is { Length: > 0 } subtype ? subtype : null,

            // The log does not keep the reception time; the sonde's GPS time is within a second
            // or two of it, and keeps reloaded flights from looking freshly heard.
            ReceivedAt = timestamp,
        };

        return frame.HasValidPosition ? frame : null;
    }

    /// <summary>Splits one CSV line, honouring double-quoted fields as written by <see cref="CsvWriter"/>.</summary>
    internal static List<string> SplitLine(string line)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;

        for (var i = 0; i < line.Length; i++)
        {
            var character = line[i];
            if (quoted)
            {
                if (character == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(character);
                }
            }
            else if (character == '"')
            {
                quoted = true;
            }
            else if (character == ',')
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else
            {
                field.Append(character);
            }
        }

        fields.Add(field.ToString());
        return fields;
    }
}

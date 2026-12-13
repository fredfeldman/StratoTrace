using System.Globalization;
using System.Text.Json.Nodes;
using StratoTrace.Core;

namespace StratoTrace.Data.SondeHub;

/// <summary>Who is uploading: the fields SondeHub attaches to every frame and to the station listing.</summary>
public sealed record SondeHubStation
{
    public required string SoftwareName { get; init; }

    public required string SoftwareVersion { get; init; }

    public required string Callsign { get; init; }

    /// <summary>[lat, lon, alt] shown on the SondeHub map, or null to keep the station off it.</summary>
    public (double Latitude, double Longitude, double AltitudeMeters)? Position { get; init; }

    public string? Antenna { get; init; }

    public string? ContactEmail { get; init; }

    /// <summary>
    /// Mark uploads as development data. SondeHub validates them but does not store them, which is
    /// how a new uploader is tested before SondeHub allows its data in.
    /// </summary>
    public bool TestMode { get; init; } = true;
}

/// <summary>
/// Converts decoded frames to the SondeHub v2 telemetry format
/// (https://github.com/projecthorus/sondehub-infra/wiki/SondeHub-Telemetry-Format), or explains
/// why a frame must not be uploaded. Rejecting here keeps bad data out of a shared database:
/// SondeHub would refuse most of these frames anyway.
/// </summary>
public static class SondeHubTelemetryFormatter
{
    /// <summary>
    /// A live frame's GPS time is within seconds of when it was heard. A larger gap means a replayed
    /// recording or a bad clock, and neither belongs in SondeHub's live database.
    /// </summary>
    public static readonly TimeSpan MaxClockDifference = TimeSpan.FromMinutes(10);

    /// <summary>SondeHub rejects positions from fewer satellites than this.</summary>
    public const int MinimumSatellites = 4;

    public static JsonObject? Format(
        SondeTelemetry frame, SondeHubStation station, double? receiveFrequencyMhz, out string? rejection)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(station);

        rejection = Validate(frame);
        if (rejection is not null)
        {
            return null;
        }

        if (!TryDescribe(frame, out var manufacturer, out var type, out var subtype, out var serial))
        {
            rejection = $"SondeHub has no mapping for {frame.Type} serial '{frame.SerialNumber}'";
            return null;
        }

        var output = new JsonObject
        {
            ["software_name"] = station.SoftwareName,
            ["software_version"] = station.SoftwareVersion,
            ["uploader_callsign"] = station.Callsign,
            ["time_received"] = FormatTime(frame.ReceivedAt),
            ["manufacturer"] = manufacturer,
            ["type"] = type,
            ["serial"] = serial,
            ["frame"] = FrameNumber(frame),
            // SondeHub wants the time exactly as the sonde sent it (GPS time for most RS41s),
            // labelled with what the decoder says it is, not converted to UTC.
            ["datetime"] = FormatTime(SentTime(frame)),
            ["lat"] = frame.Latitude,
            ["lon"] = frame.Longitude,
            ["alt"] = frame.AltitudeMeters,
            ["vel_h"] = frame.HorizontalVelocity,
            ["vel_v"] = frame.VerticalVelocity,
            ["heading"] = frame.Heading,
        };

        if (frame.TimeReference is { Length: > 0 } reference)
        {
            output["ref_datetime"] = reference;
        }

        if (frame.PositionReference is { Length: > 0 } positionReference)
        {
            output["ref_position"] = positionReference;
        }

        if (subtype is not null)
        {
            output["subtype"] = subtype;
        }

        if (station.Position is { } position)
        {
            output["uploader_position"] = StationPosition(position);
        }

        if (!string.IsNullOrWhiteSpace(station.Antenna))
        {
            output["uploader_antenna"] = station.Antenna;
        }

        // Optional fields are sent only when the sonde reported them and they are plausible.
        if (frame.SatelliteCount > 0)
        {
            output["sats"] = frame.SatelliteCount;
        }

        if (frame.TemperatureCelsius is > -273.0 and var temperature)
        {
            output["temp"] = temperature;
        }

        if (frame.RelativeHumidity is >= 0 and var humidity)
        {
            output["humidity"] = humidity;
        }

        if (frame.PressureHpa is > 0 and var pressure)
        {
            output["pressure"] = pressure;
        }

        if (frame.BatteryVolts is > 0 and var battery)
        {
            output["batt"] = battery;
        }

        if (frame.BurstKillSeconds is > 0 and var burstTimer)
        {
            output["burst_timer"] = burstTimer;
        }

        if (!string.IsNullOrWhiteSpace(frame.AuxiliaryData))
        {
            output["xdata"] = frame.AuxiliaryData;
        }

        if (receiveFrequencyMhz is > 0 and var frequency)
        {
            output["frequency"] = Math.Round(frequency, 4);
        }

        if (frame.TransmitFrequencyMhz is > 0 and var txFrequency)
        {
            output["tx_frequency"] = txFrequency;
        }

        if (station.TestMode)
        {
            output["dev"] = "StratoTrace test upload";
        }

        return output;
    }

    /// <summary>The body for PUT /listeners, which puts the station on the SondeHub map.</summary>
    public static JsonObject FormatListener(SondeHubStation station)
    {
        ArgumentNullException.ThrowIfNull(station);

        var output = new JsonObject
        {
            ["software_name"] = station.SoftwareName,
            ["software_version"] = station.SoftwareVersion,
            ["uploader_callsign"] = station.Callsign,
            ["uploader_position"] = station.Position is { } position
                ? StationPosition(position)
                : null,
            ["uploader_antenna"] = station.Antenna ?? string.Empty,
            ["mobile"] = false,
        };

        if (!string.IsNullOrWhiteSpace(station.ContactEmail))
        {
            output["uploader_contact_email"] = station.ContactEmail;
        }

        return output;
    }

    private static string? Validate(SondeTelemetry frame)
    {
        if (frame.TimeFromReceiverClock)
        {
            return "the decoder gave no time for the frame";
        }

        if (frame.IsEncrypted)
        {
            return "encrypted sonde";
        }

        if (!frame.HasValidPosition || frame.AltitudeMeters == 0)
        {
            return "no position fix";
        }

        if (frame.SatelliteCount is > 0 and < MinimumSatellites)
        {
            return $"only {frame.SatelliteCount} satellites";
        }

        var clockDifference = (frame.ReceivedAt - frame.Timestamp).Duration();
        if (clockDifference > MaxClockDifference)
        {
            return $"sonde time is {clockDifference.TotalMinutes:F0} min from receive time (replayed recording or wrong clock)";
        }

        return null;
    }

    /// <summary>Maps a frame to SondeHub's manufacturer, type, subtype and serial.</summary>
    internal static bool TryDescribe(
        SondeTelemetry frame, out string manufacturer, out string type, out string? subtype, out string serial)
    {
        var id = frame.SerialNumber.Trim();
        var reported = frame.Subtype?.Trim();
        subtype = null;

        // rs1729 writes non-Vaisala ids as PREFIX-serial ("DFM-19012345", "M10-002-2-12345");
        // SondeHub wants the part after the first dash.
        var suffix = id.IndexOf('-') is var dash and >= 0 ? id[(dash + 1)..] : id;

        (manufacturer, type, serial) = frame.Type switch
        {
            SondeType.Rs41 => ("Vaisala", "RS41", id),
            SondeType.Rs92 => ("Vaisala", "RS92", id),
            SondeType.Dfm09 or SondeType.Dfm17 => ("Graw", "DFM", suffix),
            SondeType.M10 => ("Meteomodem", "M10", suffix),
            SondeType.M20 => ("Meteomodem", "M20", suffix),
            SondeType.Imet4 => ("Intermet Systems", "iMet-4", suffix),
            SondeType.Imet54 => ("Intermet Systems",
                reported?.Equals("IMET50", StringComparison.OrdinalIgnoreCase) == true ? "iMet-50" : "iMet-54", suffix),
            SondeType.MeiseiIms100 => ("Meisei", "iMS-100", suffix),
            SondeType.MeiseiRs11g => ("Meisei", "RS-11G", suffix),
            SondeType.Lms6 => ("Lockheed Martin", "LMS6-403", suffix),
            SondeType.Mrz => ("Meteo-Radiy", "MRZ", suffix),
            _ => (string.Empty, string.Empty, string.Empty),
        };

        subtype = frame.Type switch
        {
            SondeType.Rs41 or SondeType.Rs92 when reported?.StartsWith("RS", StringComparison.OrdinalIgnoreCase) == true
                => reported.ToUpperInvariant(),
            SondeType.Dfm09 or SondeType.Dfm17 => DfmModel(reported),
            SondeType.Lms6 when reported?.StartsWith("LMS", StringComparison.OrdinalIgnoreCase) == true => reported,
            _ => null,
        };

        return manufacturer.Length > 0 && IsKnownSerial(serial);
    }

    /// <summary>
    /// The DFM model, when dfm09mod names one SondeHub knows ("0xA:DFM09" gives "DFM09"). The
    /// model comes from a byte Graw say is not reliable, so nothing is sent rather than a guess:
    /// without a name, or for models SondeHub does not list (DFM06P, DFM17P).
    /// </summary>
    private static string? DfmModel(string? reported)
    {
        var model = reported?[(reported.LastIndexOf(':') + 1)..].Replace("-", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant();
        return model is "DFM06" or "DFM09" or "DFM09P" or "DFM17" ? model : null;
    }

    /// <summary>
    /// A DFM or M20 starts transmitting before its serial is known, and rs1729 fills the gap with a
    /// placeholder. SondeHub asks that such frames are not uploaded at all.
    /// </summary>
    private static bool IsKnownSerial(string serial) =>
        serial.Length > 0
        && !serial.Contains('x', StringComparison.OrdinalIgnoreCase)
        && !serial.StartsWith("000-0-00000", StringComparison.Ordinal)
        && serial.Any(char.IsLetterOrDigit);

    /// <summary>
    /// DFM, M10 and M20 frame counters wrap or repeat, so SondeHub uses the frame time as the frame
    /// number for them.
    /// </summary>
    private static long FrameNumber(SondeTelemetry frame) => frame.Type switch
    {
        SondeType.Dfm09 or SondeType.Dfm17 or SondeType.M10 or SondeType.M20 => SentTime(frame).ToUnixTimeSeconds(),
        _ => frame.FrameNumber,
    };

    /// <summary>The time as the sonde sent it, before StratoTrace converted GPS time to UTC.</summary>
    private static DateTimeOffset SentTime(SondeTelemetry frame) => frame.ReportedTimestamp ?? frame.Timestamp;

    /// <summary>
    /// The station as [lat, lon, alt], to 5 decimal places (about 1 m) and 0.1 m: SondeHub asks for
    /// no more precision than other uploaders send.
    /// </summary>
    private static JsonArray StationPosition((double Latitude, double Longitude, double AltitudeMeters) position) =>
        new(Math.Round(position.Latitude, 5), Math.Round(position.Longitude, 5), Math.Round(position.AltitudeMeters, 1));

    internal static string FormatTime(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
}

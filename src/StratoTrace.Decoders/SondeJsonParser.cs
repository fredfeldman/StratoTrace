using System.Globalization;
using System.Text.Json;
using StratoTrace.Core;

namespace StratoTrace.Decoders;

/// <summary>
/// Parses the one-object-per-line JSON emitted by the rs1729 decoders when run with
/// <c>--json</c>. The schema is shared across sonde types, with per-type extras.
/// </summary>
/// <remarks>
/// Written against the decoders' output format, which is a factual interchange interface.
/// Contains no code derived from the GPL-3.0 rs1729 sources.
/// </remarks>
public static class SondeJsonParser
{
    public static bool TryParse(string line, out SondeTelemetry? telemetry)
    {
        telemetry = null;

        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var trimmed = line.Trim();
        if (trimmed[0] != '{')
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;

            if (!root.TryGetProperty("type", out var typeElement))
            {
                return false;
            }

            // A frame without a usable position is not worth surfacing.
            if (!TryGetDouble(root, "lat", out var latitude) ||
                !TryGetDouble(root, "lon", out var longitude) ||
                !TryGetDouble(root, "alt", out var altitude))
            {
                return false;
            }

            // Tracking is keyed by serial: a frame without one cannot be attributed to a sonde,
            // and a shared placeholder would merge every such sonde into one bogus track.
            var serial = GetString(root, "id")?.Trim();
            if (string.IsNullOrEmpty(serial) || IsPlaceholderSerial(serial))
            {
                return false;
            }

            var txFrequencyKhz = GetInt32(root, "tx_frequency");
            var type = ParseType(typeElement.GetString(), GetString(root, "subtype"));
            var frame = GetInt32(root, "frame") ?? 0;
            var now = DateTimeOffset.UtcNow;
            var datetime = GetString(root, "datetime");
            var reference = GetString(root, "ref_datetime")?.Trim();
            var reported = ParseReportedTime(datetime, now);
            var timestamp = ParseTimestamp(datetime, reference, now);

            if (type == SondeType.Imet4)
            {
                // Hashed from the time as sent, like radiosonde_auto_rx, so both name it the same.
                serial = Imet4Serial(reported ?? timestamp, frame, GetInt32(root, "freq"));
            }

            telemetry = new SondeTelemetry
            {
                Type = type,
                SerialNumber = serial,
                FrameNumber = frame,
                Timestamp = timestamp,
                ReportedTimestamp = reported is { } sent && sent != timestamp ? sent : null,
                TimeReference = string.IsNullOrEmpty(reference) ? null : reference,
                TimeFromReceiverClock = reported is null,
                PositionReference = GetString(root, "ref_position")?.Trim() is { Length: > 0 } positionReference ? positionReference : null,
                Latitude = latitude,
                Longitude = longitude,
                AltitudeMeters = altitude,
                HorizontalVelocity = TryGetDouble(root, "vel_h", out var vh) ? vh : 0,
                VerticalVelocity = TryGetDouble(root, "vel_v", out var vv) ? vv : 0,
                Heading = TryGetDouble(root, "heading", out var heading) ? heading : 0,
                SatelliteCount = GetInt32(root, "sats") ?? 0,
                TemperatureCelsius = TryGetDouble(root, "temp", out var temp) ? temp : null,
                RelativeHumidity = TryGetDouble(root, "humidity", out var rh) ? rh : null,
                PressureHpa = TryGetDouble(root, "pressure", out var pressure) ? pressure : null,
                BatteryVolts = TryGetDouble(root, "batt", out var batt) ? batt : null,
                BurstKillSeconds = GetInt32(root, "bt"),
                Subtype = GetString(root, "subtype"),
                IsEncrypted = root.TryGetProperty("encrypted", out var enc) &&
                              enc.ValueKind == JsonValueKind.True,
                FrequencyKhz = txFrequencyKhz ?? GetInt32(root, "freq"),
                // "freq" is usually just the --jsn_cfq channel echoed back; only "tx_frequency"
                // is decoded from the sonde (rs41mod, rs92mod, meisei100mod; always kHz).
                TransmitFrequencyMhz = txFrequencyKhz is > 0 ? txFrequencyKhz.Value / 1000.0 : null,
                AuxiliaryData = GetString(root, "aux"),
            };

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static SondeType ParseType(string? type, string? subtype)
    {
        // The family comes from "type"; "subtype" only refines it. Subtypes are not family-prefixed
        // for every decoder: dfm09mod writes "0xA:DFM09", m10m20mod "0x%02X", lms6Xmod "MK2A",
        // imet54mod "IMET50". Letting the subtype decide would mislabel all of those.
        var family = type?.Trim().ToUpperInvariant() ?? string.Empty;
        var sub = subtype?.Trim().ToUpperInvariant() ?? string.Empty;

        if (family.Length == 0)
        {
            // No family: fall back to a family-prefixed subtype such as "RS41-SG".
            family = sub;
        }

        return family switch
        {
            var f when f.StartsWith("RS41", StringComparison.Ordinal) => SondeType.Rs41,
            var f when f.StartsWith("RS92", StringComparison.Ordinal) => SondeType.Rs92,
            var f when f.StartsWith("DFM", StringComparison.Ordinal) =>
                sub.Contains("DFM17", StringComparison.Ordinal) || sub.Contains("DFM-17", StringComparison.Ordinal)
                    ? SondeType.Dfm17
                    : SondeType.Dfm09,
            var f when f.StartsWith("M20", StringComparison.Ordinal) => SondeType.M20,
            var f when f.StartsWith("M10", StringComparison.Ordinal) => SondeType.M10,
            // imet54mod reports type "IMET5" for both iMet-54 and iMet-50.
            var f when f.StartsWith("IMET5", StringComparison.Ordinal) => SondeType.Imet54,
            var f when f.StartsWith("IMET", StringComparison.Ordinal) => SondeType.Imet4,
            var f when f.StartsWith("MEISEI", StringComparison.Ordinal) =>
                sub.StartsWith("RS11G", StringComparison.Ordinal) ? SondeType.MeiseiRs11g : SondeType.MeiseiIms100,
            var f when f.StartsWith("IMS100", StringComparison.Ordinal) => SondeType.MeiseiIms100,
            var f when f.StartsWith("RS11G", StringComparison.Ordinal) => SondeType.MeiseiRs11g,
            // lms6Xmod reports type "LMS" with subtypes "LMS6-403", "LMSX-403", "MK2A", ...
            var f when f.StartsWith("LMS", StringComparison.Ordinal) => SondeType.Lms6,
            var f when f.StartsWith("MRZ", StringComparison.Ordinal) => SondeType.Mrz,
            _ => SondeType.Unknown,
        };
    }

    /// <summary>GPS-UTC offset in seconds, unchanged since 2017-01-01.</summary>
    internal const int GpsUtcLeapSeconds = 18;

    /// <summary>
    /// What a decoder sends before it has the whole serial: dfm09mod "DFM-xxxxxxxx" and m10m20mod
    /// "000-0-00000". Tracking them would put a short bogus sonde on the map and in the flight log.
    /// </summary>
    internal static bool IsPlaceholderSerial(string serial) =>
        serial.Contains("xxxx", StringComparison.OrdinalIgnoreCase)
        || serial.Contains("000-0-00000", StringComparison.Ordinal);

    /// <summary>
    /// imet4iq reports every iMet-4 as "iMet": the sonde sends no serial. A sonde is told apart by
    /// when it was switched on (frame time less one second per frame) and its channel, hashed into
    /// "IMET-" and 8 hex digits. This is radiosonde_auto_rx's imet_unique_id exactly (channel
    /// rounded to 100 kHz, the iMet step, written "403.000 MHz", then its default station code
    /// "SONDE"), so StratoTrace and auto_rx stations give one sonde the same serial on SondeHub.
    /// </summary>
    internal static string Imet4Serial(DateTimeOffset timestamp, int frame, int? channelKhz)
    {
        var poweredOn = timestamp.UtcDateTime.AddSeconds(-frame);
        var channelMhz = channelKhz is > 0 ? Math.Round(channelKhz.Value / 100.0, MidpointRounding.ToEven) / 10.0 : 0;
        var key = poweredOn.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            + channelMhz.ToString("F3", CultureInfo.InvariantCulture) + " MHz"
            + "SONDE";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(key));
        return "IMET-" + Convert.ToHexString(hash)[^8..];
    }

    /// <summary>
    /// The sonde's time exactly as the decoder wrote it, with no leap-second correction, or null
    /// when there is no readable time.
    /// </summary>
    internal static DateTimeOffset? ParseReportedTime(string? value, DateTimeOffset now)
    {
        // imet4iq sends only the time of day ("12:34:56Z"). Take the date that puts it nearest now,
        // so a frame just before UTC midnight is not dated almost a day ahead.
        if (IsTimeOfDayOnly(value, out var timeOfDay))
        {
            var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).Add(timeOfDay);
            return (today - now).TotalHours switch
            {
                > 12 => today.AddDays(-1),
                < -12 => today.AddDays(1),
                _ => today,
            };
        }

        return DateTimeOffset.TryParse(
            value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static bool IsTimeOfDayOnly(string? value, out TimeSpan timeOfDay)
    {
        timeOfDay = default;
        return value is { Length: 9 } && value[^1] is 'Z' or 'z' &&
               TimeSpan.TryParseExact(value[..8], @"hh\:mm\:ss", CultureInfo.InvariantCulture, out timeOfDay);
    }

    /// <summary>The sonde's time in UTC, or <paramref name="now"/> when it sent none.</summary>
    internal static DateTimeOffset ParseTimestamp(string? value, string? reference, DateTimeOffset now)
    {
        if (ParseReportedTime(value, now) is not { } parsed)
        {
            return now;
        }

        if (IsTimeOfDayOnly(value, out _))
        {
            return parsed;
        }

        // The decoders label the "Z" datetime with ref_datetime. "GPS" (rs41mod from the regular
        // GPS subframes, rs92mod, M20 in m10m20mod, mXXmod) means GPS time, which runs ahead of UTC
        // by the leap-second count; "UTC" (rs41mod on the 0x50dd u-blox PVT firmware, M10 in
        // m10m20mod, m10mod, imet54mod) is already corrected. Without the field, left as-is.
        return string.Equals(reference?.Trim(), "GPS", StringComparison.OrdinalIgnoreCase)
            ? parsed.AddSeconds(-GpsUtcLeapSeconds)
            : parsed;
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static int? GetInt32(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number
            ? element.TryGetInt32(out var value) ? value : null
            : null;

    private static bool TryGetDouble(JsonElement root, string name, out double value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element) &&
               element.ValueKind == JsonValueKind.Number &&
               element.TryGetDouble(out value);
    }
}

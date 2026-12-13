using System.Globalization;
using System.Text.Json;
using StratoTrace.Core;

namespace StratoTrace.Data.SondeHub;

/// <summary>A SondeHub uploader that reports itself as mobile: a car chasing a sonde.</summary>
public sealed record ChaseVehicle(
    string Callsign,
    double Latitude,
    double Longitude,
    double? AltitudeMeters,
    DateTimeOffset LastReported);

/// <summary>A place to look for chase vehicles around: the station or a sonde.</summary>
public readonly record struct ChaseSearchPoint(double Latitude, double Longitude);

/// <summary>
/// Reads SondeHub's <c>GET /listeners/telemetry</c> response. It is an object keyed by
/// <c>uploader_callsign</c>, each holding an object keyed by time, each holding the listener
/// document the uploader sent: <c>uploader_position</c> as <c>[lat, lon, alt]</c>, <c>mobile</c>
/// (true for a chase car) and <c>ts</c>, the time SondeHub received it. Parsing is lenient: a
/// malformed entry is skipped, not fatal.
/// </summary>
public static class ChaseVehicleParser
{
    /// <summary>
    /// The latest report of each uploader, kept only if that report says it is mobile. A car
    /// that has since reported as a fixed station is not a chase vehicle any more.
    /// </summary>
    public static IReadOnlyList<ChaseVehicle> Parse(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return [];
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            var vehicles = new List<ChaseVehicle>();
            foreach (var uploader in document.RootElement.EnumerateObject())
            {
                if (uploader.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                (JsonElement Report, DateTimeOffset At)? latest = null;
                foreach (var entry in uploader.Value.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var at = ReadTime(entry.Value, "ts") ?? ParseTime(entry.Name);
                    if (at is { } time && (latest is null || time > latest.Value.At))
                    {
                        latest = (entry.Value, time);
                    }
                }

                if (latest is { } found && ToVehicle(uploader.Name, found.Report, found.At) is { } vehicle)
                {
                    vehicles.Add(vehicle);
                }
            }

            return vehicles;
        }
    }

    /// <summary>
    /// Reads one message of SondeHub's live <c>batch-listener</c> feed: an array of listener
    /// documents as uploaded, each with <c>ts</c>, the time SondeHub received it. The mobile ones
    /// are returned; a report without <c>ts</c> is taken as received <paramref name="now"/>.
    /// </summary>
    public static IReadOnlyList<ChaseVehicle> ParseBatch(string json, DateTimeOffset now)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return [];
        }

        using (document)
        {
            var reports = document.RootElement.ValueKind switch
            {
                JsonValueKind.Array => document.RootElement.EnumerateArray().ToList(),
                JsonValueKind.Object => [document.RootElement],
                _ => [],
            };

            var vehicles = new List<ChaseVehicle>();
            foreach (var report in reports.Where(report => report.ValueKind == JsonValueKind.Object))
            {
                if (report.TryGetProperty("uploader_callsign", out var name) && name.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(name.GetString())
                    && ToVehicle(name.GetString()!, report, ReadTime(report, "ts") ?? now) is { } vehicle)
                {
                    vehicles.Add(vehicle);
                }
            }

            return vehicles;
        }
    }

    private static ChaseVehicle? ToVehicle(string key, JsonElement report, DateTimeOffset at)
    {
        if (!report.TryGetProperty("mobile", out var mobile) || mobile.ValueKind != JsonValueKind.True)
        {
            return null;
        }

        if (!report.TryGetProperty("uploader_position", out var position)
            || position.ValueKind != JsonValueKind.Array
            || position.GetArrayLength() < 2
            || ReadNumber(position[0]) is not { } latitude
            || ReadNumber(position[1]) is not { } longitude
            || Math.Abs(latitude) > 90 || Math.Abs(longitude) > 180
            || (latitude == 0 && longitude == 0))
        {
            return null;
        }

        var altitude = position.GetArrayLength() >= 3 ? ReadNumber(position[2]) : null;
        var callsign = report.TryGetProperty("uploader_callsign", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString()
            : null;
        callsign = string.IsNullOrWhiteSpace(callsign) ? key : callsign.Trim();

        return new ChaseVehicle(callsign, latitude, longitude, altitude, at);
    }

    private static double? ReadNumber(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number when element.TryGetDouble(out var value) && double.IsFinite(value) => value,
        JsonValueKind.String when double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                                  && double.IsFinite(value) => value,
        _ => null,
    };

    private static DateTimeOffset? ReadTime(JsonElement report, string property) =>
        report.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? ParseTime(value.GetString())
            : null;

    private static DateTimeOffset? ParseTime(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? time
            : null;
}

/// <summary>
/// Keeps the chase vehicles last reported by SondeHub, and picks the ones to draw: those near the
/// station or a sonde that have reported recently. Not thread-safe; use it from one thread.
/// </summary>
public sealed class ChaseVehicleTracker
{
    /// <summary>A vehicle not heard from for this long is dropped.</summary>
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromMinutes(10);

    /// <summary>How far from the station or a sonde a vehicle may be and still be shown.</summary>
    public const double DefaultRadiusMeters = 300_000;

    private readonly Dictionary<string, ChaseVehicle> _vehicles = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan MaxAge { get; init; } = DefaultMaxAge;

    public double RadiusMeters { get; init; } = DefaultRadiusMeters;

    /// <summary>Every vehicle held, near or not.</summary>
    public int Count => _vehicles.Count;

    /// <summary>Takes in a new set of reports. A report older than the one held is ignored.</summary>
    public void Update(IEnumerable<ChaseVehicle> reports)
    {
        ArgumentNullException.ThrowIfNull(reports);

        foreach (var report in reports)
        {
            if (!_vehicles.TryGetValue(report.Callsign, out var held) || report.LastReported >= held.LastReported)
            {
                _vehicles[report.Callsign] = report;
            }
        }
    }

    /// <summary>Drops vehicles that have stopped reporting.</summary>
    public void Expire(DateTimeOffset now)
    {
        foreach (var stale in _vehicles.Values.Where(vehicle => now - vehicle.LastReported > MaxAge).ToList())
        {
            _vehicles.Remove(stale.Callsign);
        }
    }

    public void Clear() => _vehicles.Clear();

    /// <summary>
    /// The vehicles to draw: reported within <see cref="MaxAge"/> and within
    /// <see cref="RadiusMeters"/> of at least one search point, sorted by callsign.
    /// </summary>
    public IReadOnlyList<ChaseVehicle> Near(IEnumerable<ChaseSearchPoint> points, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(points);

        var around = points.ToList();
        if (around.Count == 0)
        {
            return [];
        }

        return [.. _vehicles.Values
            .Where(vehicle => now - vehicle.LastReported <= MaxAge)
            .Where(vehicle => around.Any(point =>
                GeoMath.DistanceMeters(point.Latitude, point.Longitude, vehicle.Latitude, vehicle.Longitude) <= RadiusMeters))
            .OrderBy(vehicle => vehicle.Callsign, StringComparer.OrdinalIgnoreCase)];
    }
}

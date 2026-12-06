using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace StratoTrace.Data;

/// <summary>
/// Imports radiosonde launch sites from SondeHub. The SondeHub v2 <c>/sites</c> endpoint returns
/// an object keyed by station id, each entry carrying <c>station_name</c>, <c>position</c> as
/// <c>[lon, lat]</c>, <c>alt</c>, <c>rs_types</c> and <c>times</c>. Flat records with
/// <c>lat</c>/<c>lon</c> (or <c>latitude</c>/<c>longitude</c>), and arrays of records, are also
/// accepted. Parsing is lenient: a malformed field or record is skipped, not fatal.
/// </summary>
public sealed class SondeHubImporter(
    StratoTraceDbContext context,
    HttpClient httpClient,
    ILogger<SondeHubImporter> logger)
{
    public const string DefaultEndpoint = "https://api.v2.sondehub.org/sites";

    public async Task<int> ImportLaunchSitesAsync(
        string cachePath,
        string endpoint = DefaultEndpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cachePath);

        IReadOnlyList<LaunchSite>? sites = null;

        string? json = null;
        try
        {
            json = await httpClient.GetStringAsync(endpoint, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                   && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "SondeHub unavailable");
        }

        if (json is not null)
        {
            sites = TryParseSites(json);
            if (sites is null)
            {
                logger.LogWarning("SondeHub returned no usable launch sites; keeping the existing cache");
            }
            else
            {
                // Only a payload that parsed replaces the cache, so a bad response cannot destroy it.
                await TryWriteCacheAsync(cachePath, json, cancellationToken).ConfigureAwait(false);
            }
        }

        if (sites is null)
        {
            if (!File.Exists(cachePath))
            {
                logger.LogWarning("No launch-site data from SondeHub and no cache exists");
                return 0;
            }

            logger.LogInformation("Importing cached launch sites from {Path}", cachePath);
            var cached = await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
            sites = TryParseSites(cached);
            if (sites is null)
            {
                logger.LogWarning("Launch-site cache {Path} contains no usable sites", cachePath);
                return 0;
            }
        }

        var imported = await UpsertAsync(sites, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Imported {Count} launch sites from SondeHub", imported);
        return imported;
    }

    private async Task<int> UpsertAsync(IReadOnlyList<LaunchSite> sites, CancellationToken cancellationToken)
    {
        var ids = sites.Select(site => site.StationId!).ToHashSet(StringComparer.Ordinal);

        var existing = await context.LaunchSites
            .Where(site => site.StationId != null && ids.Contains(site.StationId))
            .OrderBy(site => site.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Earlier versions could insert the same station twice; fold any such duplicates into
        // the oldest row so lookups by station id are unambiguous again.
        var canonical = new Dictionary<string, LaunchSite>(StringComparer.Ordinal);
        var duplicates = new List<(LaunchSite Extra, LaunchSite Keep)>();
        foreach (var site in existing)
        {
            if (canonical.TryGetValue(site.StationId!, out var keep))
            {
                duplicates.Add((site, keep));
            }
            else
            {
                canonical[site.StationId!] = site;
            }
        }

        if (duplicates.Count > 0)
        {
            var extraIds = duplicates.Select(pair => pair.Extra.Id).ToList();
            var keepFor = duplicates.ToDictionary(pair => pair.Extra.Id, pair => pair.Keep);
            var orphans = await context.Sondes
                .Where(sonde => sonde.LaunchSiteId != null && extraIds.Contains(sonde.LaunchSiteId.Value))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var sonde in orphans)
            {
                var keep = keepFor[sonde.LaunchSiteId!.Value];
                sonde.LaunchSite = keep;
                sonde.LaunchSiteId = keep.Id;
            }

            context.LaunchSites.RemoveRange(duplicates.Select(pair => pair.Extra));
            logger.LogInformation("Merged {Count} duplicate launch sites", duplicates.Count);
        }

        foreach (var site in sites)
        {
            if (canonical.TryGetValue(site.StationId!, out var row))
            {
                row.Name = site.Name;
                row.Latitude = site.Latitude;
                row.Longitude = site.Longitude;
                row.AltitudeMeters = site.AltitudeMeters;
                row.Country = site.Country ?? row.Country;
            }
            else
            {
                context.LaunchSites.Add(site);
                canonical[site.StationId!] = site;
            }
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return sites.Count;
    }

    private async Task TryWriteCacheAsync(string cachePath, string json, CancellationToken cancellationToken)
    {
        try
        {
            var directory = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // Write beside and swap in, so an interrupted write cannot leave a truncated cache.
            var temporary = cachePath + ".tmp";
            await File.WriteAllTextAsync(temporary, json, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, cachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not update launch-site cache {Path}", cachePath);
        }
    }

    /// <summary>
    /// Parses a launch-site payload. Returns null when it is not JSON or holds no usable site,
    /// distinct sites otherwise (the last record wins when a station id repeats).
    /// </summary>
    private static IReadOnlyList<LaunchSite>? TryParseSites(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            IEnumerable<(string StationId, JsonElement Value)> entries = root.ValueKind switch
            {
                JsonValueKind.Array => root.EnumerateArray().Select(value => (string.Empty, value)),
                JsonValueKind.Object => root.EnumerateObject().Select(property => (property.Name, property.Value)),
                _ => [],
            };

            var sites = new Dictionary<string, LaunchSite>(StringComparer.Ordinal);
            foreach (var (key, value) in entries)
            {
                if (TryParseSite(key, value) is { } site)
                {
                    sites[site.StationId!] = site;
                }
            }

            return sites.Count == 0 ? null : [.. sites.Values];
        }
    }

    private static LaunchSite? TryParseSite(string key, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var latitude = ReadDouble(value, "lat", "latitude");
        var longitude = ReadDouble(value, "lon", "longitude");

        // SondeHub /sites: "position": [lon, lat] (GeoJSON order).
        if ((latitude is null || longitude is null)
            && value.TryGetProperty("position", out var position)
            && position.ValueKind == JsonValueKind.Array
            && position.GetArrayLength() >= 2)
        {
            longitude ??= ToDouble(position[0]);
            latitude ??= ToDouble(position[1]);
        }

        if (latitude is not { } lat || longitude is not { } lon
            || !double.IsFinite(lat) || !double.IsFinite(lon)
            || Math.Abs(lat) > 90 || Math.Abs(lon) > 180)
        {
            return null;
        }

        var stationId = ReadString(value, "station", "station_id", "stationId");
        if (string.IsNullOrWhiteSpace(stationId))
        {
            stationId = key;
        }

        if (string.IsNullOrWhiteSpace(stationId))
        {
            return null;
        }

        stationId = stationId.Trim();
        var altitude = ReadDouble(value, "alt", "altitude");

        return new LaunchSite
        {
            Name = ReadString(value, "station_name", "name") is { Length: > 0 } name ? name : stationId,
            StationId = stationId,
            Latitude = lat,
            Longitude = lon,
            AltitudeMeters = altitude is { } a && double.IsFinite(a) ? a : 0,
            Country = ReadString(value, "country"),
        };
    }

    private static string? ReadString(JsonElement value, params string[] names)
    {
        foreach (var name in names)
        {
            if (value.TryGetProperty(name, out var property))
            {
                switch (property.ValueKind)
                {
                    case JsonValueKind.String:
                        return property.GetString();
                    case JsonValueKind.Number:
                        // Station ids such as 10135 are sometimes sent as numbers.
                        return property.GetRawText();
                }
            }
        }

        return null;
    }

    private static double? ReadDouble(JsonElement value, params string[] names)
    {
        foreach (var name in names)
        {
            if (value.TryGetProperty(name, out var property) && ToDouble(property) is { } result)
            {
                return result;
            }
        }

        return null;
    }

    /// <summary>A number, or a string holding one; anything else is treated as absent.</summary>
    private static double? ToDouble(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number when element.TryGetDouble(out var number) => number,
        JsonValueKind.String when double.TryParse(
            element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null,
    };
}

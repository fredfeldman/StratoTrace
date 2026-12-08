using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StratoTrace.Core;

namespace StratoTrace.Data;

/// <summary>
/// Read/write access to the sonde catalogue. Everything the app hears is recorded here, so the
/// database builds itself from actual receptions rather than needing to be curated by hand.
/// </summary>
public sealed class SondeCatalog(StratoTraceDbContext context, ILogger<SondeCatalog> logger)
{
    public async Task<IReadOnlyList<Sonde>> GetSondesAsync(
        string? search = null,
        SondeType? type = null,
        TimeSpan? heardWithin = null,
        CancellationToken cancellationToken = default)
    {
        var query = context.Sondes.Include(sonde => sonde.LaunchSite).AsNoTracking();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(sonde =>
                EF.Functions.Like(sonde.SerialNumber, $"%{term}%") ||
                (sonde.Notes != null && EF.Functions.Like(sonde.Notes, $"%{term}%")));
        }

        if (type is not null)
        {
            query = query.Where(sonde => sonde.Type == type);
        }

        if (heardWithin is not null)
        {
            var cutoff = DateTimeOffset.UtcNow - heardWithin.Value;
            query = query.Where(sonde => sonde.LastHeard >= cutoff);
        }

        return await query
            .OrderByDescending(sonde => sonde.LastHeard)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>How many sondes the catalogue holds, before any filter.</summary>
    public Task<int> CountSondesAsync(CancellationToken cancellationToken = default) =>
        context.Sondes.CountAsync(cancellationToken);

    public Task<List<FrequencyPlanEntry>> GetFrequencyPlanAsync(
        string? region = null, CancellationToken cancellationToken = default)
    {
        var query = context.FrequencyPlan.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(region))
        {
            query = query.Where(entry => entry.Region == region);
        }

        return query
            .OrderBy(entry => entry.FrequencyKhz)
            .ToListAsync(cancellationToken);
    }

    public Task<List<string>> GetRegionsAsync(CancellationToken cancellationToken = default) =>
        context.FrequencyPlan
            .AsNoTracking()
            .Select(entry => entry.Region)
            .Distinct()
            .OrderBy(region => region)
            .ToListAsync(cancellationToken);

    public Task<List<LaunchSite>> GetLaunchSitesAsync(CancellationToken cancellationToken = default) =>
        context.LaunchSites
            .AsNoTracking()
            .OrderBy(site => site.Name)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// Records a decoded frame against its sonde, creating the entry on first contact.
    /// Returns the stored sonde so callers can show what the catalogue now knows.
    /// </summary>
    public async Task<Sonde> RecordAsync(
        SondeTelemetry telemetry,
        int? frequencyKhz = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        var sonde = await context.Sondes
            .FirstOrDefaultAsync(s => s.SerialNumber == telemetry.SerialNumber, cancellationToken)
            .ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;

        if (sonde is null)
        {
            sonde = new Sonde
            {
                SerialNumber = telemetry.SerialNumber,
                Type = telemetry.Type,
                FirstHeard = now,
                FrequencyKhz = frequencyKhz ?? telemetry.FrequencyKhz ?? 0,
            };

            context.Sondes.Add(sonde);
            logger.LogInformation(
                "New sonde {Serial} ({Type}) at {Frequency} kHz",
                sonde.SerialNumber, sonde.Type, sonde.FrequencyKhz);
        }

        sonde.LastHeard = now;
        sonde.FrameCount++;
        sonde.Subtype = telemetry.Subtype ?? sonde.Subtype;

        if (telemetry.HasValidPosition)
        {
            sonde.LastLatitude = telemetry.Latitude;
            sonde.LastLongitude = telemetry.Longitude;
            sonde.LastAltitudeMeters = telemetry.AltitudeMeters;

            if (telemetry.AltitudeMeters > (sonde.MaxAltitudeMeters ?? double.MinValue))
            {
                sonde.MaxAltitudeMeters = telemetry.AltitudeMeters;
            }
        }

        // A later reading of the actual transmit frequency is better than the tuned estimate.
        var reported = frequencyKhz ?? telemetry.FrequencyKhz;
        if (reported is > 0)
        {
            sonde.FrequencyKhz = reported.Value;
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return sonde;
    }

    public async Task SetBurstAltitudeAsync(
        string serialNumber, double altitudeMeters, CancellationToken cancellationToken = default)
    {
        var sonde = await context.Sondes
            .FirstOrDefaultAsync(s => s.SerialNumber == serialNumber, cancellationToken)
            .ConfigureAwait(false);

        if (sonde is null)
        {
            return;
        }

        sonde.BurstAltitudeMeters = altitudeMeters;
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> DeleteOlderThanAsync(
        TimeSpan age, CancellationToken cancellationToken = default)
    {
        var cutoff = DateTimeOffset.UtcNow - age;
        return await context.Sondes
            .Where(sonde => sonde.LastHeard < cutoff)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}

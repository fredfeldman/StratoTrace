using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StratoTrace.Core;

namespace StratoTrace.Data;

/// <summary>
/// Creates the database and populates the frequency plan on first run.
/// </summary>
public sealed class DatabaseInitializer(StratoTraceDbContext context, ILogger<DatabaseInitializer> logger)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);

        if (await context.FrequencyPlan.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        context.FrequencyPlan.AddRange(BuildDefaultPlan());
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        logger.LogInformation("Seeded default frequency plan");
    }

    /// <summary>
    /// Radiosondes are allocated 400.15-406 MHz worldwide. Operators pick channels regionally,
    /// so this seeds the commonly used grids rather than pretending to be authoritative — the
    /// list is meant to be edited once the local pattern is known.
    /// </summary>
    private static IEnumerable<FrequencyPlanEntry> BuildDefaultPlan()
    {
        // Europe: 100 kHz grid across the busiest part of the band.
        for (var khz = 400_500; khz <= 406_000; khz += 100)
        {
            yield return new FrequencyPlanEntry
            {
                Region = "Europe",
                FrequencyKhz = khz,
                ExpectedType = SondeType.Rs41,
                Notes = "100 kHz grid",
            };
        }

        // North America: RS41 and iMet on a coarser spacing.
        foreach (var khz in new[]
                 {
                     400_500, 401_000, 401_500, 402_000, 402_500, 403_000,
                     403_500, 404_000, 404_500, 405_000, 405_500, 406_000,
                 })
        {
            yield return new FrequencyPlanEntry
            {
                Region = "North America",
                FrequencyKhz = khz,
                ExpectedType = SondeType.Rs41,
                Notes = "500 kHz grid",
            };
        }

        // The narrow slice most commonly used for scanning when the local plan is unknown.
        foreach (var khz in new[] { 402_700, 403_000, 403_500, 404_000, 404_500, 405_000 })
        {
            yield return new FrequencyPlanEntry
            {
                Region = "Common",
                FrequencyKhz = khz,
                Notes = "Frequently used worldwide",
            };
        }
    }
}

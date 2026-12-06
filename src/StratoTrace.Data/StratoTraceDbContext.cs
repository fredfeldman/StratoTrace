using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace StratoTrace.Data;

public class StratoTraceDbContext(DbContextOptions<StratoTraceDbContext> options) : DbContext(options)
{
    /// <summary>
    /// SQLite has no native date type and stores <see cref="DateTimeOffset"/> as text, which it
    /// refuses to ORDER BY or compare. Persisting Unix milliseconds keeps ordering and range
    /// filters working while leaving the model typed.
    /// </summary>
    private static readonly ValueConverter<DateTimeOffset, long> TimestampConverter = new(
        value => value.ToUnixTimeMilliseconds(),
        value => DateTimeOffset.FromUnixTimeMilliseconds(value));

    public DbSet<Sonde> Sondes => Set<Sonde>();

    public DbSet<LaunchSite> LaunchSites => Set<LaunchSite>();

    public DbSet<FrequencyPlanEntry> FrequencyPlan => Set<FrequencyPlanEntry>();

    public static string DefaultDatabasePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StratoTrace",
        "stratotrace.db");

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Sonde>(entity =>
        {
            entity.HasIndex(sonde => sonde.SerialNumber).IsUnique();
            entity.HasIndex(sonde => sonde.LastHeard);
            entity.HasIndex(sonde => sonde.FrequencyKhz);

            entity.Property(sonde => sonde.FirstHeard).HasConversion(TimestampConverter);
            entity.Property(sonde => sonde.LastHeard).HasConversion(TimestampConverter);

            entity.HasOne(sonde => sonde.LaunchSite)
                .WithMany(site => site.Sondes)
                .HasForeignKey(sonde => sonde.LaunchSiteId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.Ignore(sonde => sonde.FrequencyMhz);
        });

        modelBuilder.Entity<LaunchSite>(entity =>
        {
            entity.HasIndex(site => site.Name);
            entity.HasIndex(site => site.StationId);
        });

        modelBuilder.Entity<FrequencyPlanEntry>(entity =>
        {
            entity.HasIndex(plan => new { plan.Region, plan.FrequencyKhz }).IsUnique();
            entity.Ignore(plan => plan.FrequencyMhz);
        });
    }
}

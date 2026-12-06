using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;
using StratoTrace.Data;

namespace StratoTrace.Data.Tests;

/// <summary>
/// Exercises the catalogue against a real SQLite database (in memory) rather than the EF
/// in-memory provider, so indexes, constraints and SQL translation are genuinely covered.
/// </summary>
public class SondeCatalogTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private StratoTraceDbContext _context = null!;
    private SondeCatalog _catalog = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Filename=:memory:");
        await _connection.OpenAsync();

        var options = new DbContextOptionsBuilder<StratoTraceDbContext>()
            .UseSqlite(_connection)
            .Options;

        _context = new StratoTraceDbContext(options);
        await _context.Database.MigrateAsync();

        _catalog = new SondeCatalog(_context, NullLogger<SondeCatalog>.Instance);
    }

    public async Task DisposeAsync()
    {
        await _context.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private static SondeTelemetry Frame(
        string serial = "V1234567",
        double altitude = 10_000,
        int? frequencyKhz = 405_800,
        SondeType type = SondeType.Rs41,
        double latitude = 52.0,
        double longitude = 13.0) => new()
        {
            Type = type,
            SerialNumber = serial,
            FrameNumber = 1,
            Timestamp = DateTimeOffset.UtcNow,
            Latitude = latitude,
            Longitude = longitude,
            AltitudeMeters = altitude,
            FrequencyKhz = frequencyKhz,
            Subtype = "RS41-SG",
        };

    [Fact]
    public async Task MigrationsCreateTheSchema()
    {
        var applied = await _context.Database.GetAppliedMigrationsAsync();
        Assert.NotEmpty(applied);
    }

    [Fact]
    public async Task FirstReceptionCreatesTheSonde()
    {
        var sonde = await _catalog.RecordAsync(Frame());

        Assert.Equal("V1234567", sonde.SerialNumber);
        Assert.Equal(SondeType.Rs41, sonde.Type);
        Assert.Equal(405_800, sonde.FrequencyKhz);
        Assert.Equal(405.8, sonde.FrequencyMhz, 3);
        Assert.Equal(1, sonde.FrameCount);
        Assert.Equal("RS41-SG", sonde.Subtype);
    }

    [Fact]
    public async Task RepeatedReceptionsUpdateRatherThanDuplicate()
    {
        await _catalog.RecordAsync(Frame(altitude: 10_000));
        await _catalog.RecordAsync(Frame(altitude: 12_000));
        var sonde = await _catalog.RecordAsync(Frame(altitude: 11_000));

        Assert.Equal(3, sonde.FrameCount);
        Assert.Equal(11_000, sonde.LastAltitudeMeters);

        // The peak must survive a later, lower reading.
        Assert.Equal(12_000, sonde.MaxAltitudeMeters);
        Assert.Single(await _catalog.GetSondesAsync());
    }

    [Fact]
    public async Task FramesWithoutAPositionDoNotOverwriteTheLastKnownFix()
    {
        await _catalog.RecordAsync(Frame(latitude: 52.5, longitude: 13.5));
        var sonde = await _catalog.RecordAsync(Frame(latitude: 0, longitude: 0));

        Assert.Equal(52.5, sonde.LastLatitude);
        Assert.Equal(13.5, sonde.LastLongitude);
    }

    [Fact]
    public async Task AnExplicitFrequencyOverridesTheReportedOne()
    {
        var sonde = await _catalog.RecordAsync(Frame(frequencyKhz: 405_800), frequencyKhz: 405_810);

        Assert.Equal(405_810, sonde.FrequencyKhz);
    }

    [Fact]
    public async Task SearchMatchesPartialSerials()
    {
        await _catalog.RecordAsync(Frame(serial: "V1234567"));
        await _catalog.RecordAsync(Frame(serial: "S7654321"));

        var results = await _catalog.GetSondesAsync(search: "234");

        Assert.Single(results);
        Assert.Equal("V1234567", results[0].SerialNumber);
    }

    [Fact]
    public async Task ResultsCanBeFilteredByTypeAndRecency()
    {
        await _catalog.RecordAsync(Frame(serial: "A1", type: SondeType.Rs41));
        await _catalog.RecordAsync(Frame(serial: "B2", type: SondeType.Dfm09));

        var rs41 = await _catalog.GetSondesAsync(type: SondeType.Rs41);
        Assert.Single(rs41);
        Assert.Equal("A1", rs41[0].SerialNumber);

        var recent = await _catalog.GetSondesAsync(heardWithin: TimeSpan.FromMinutes(5));
        Assert.Equal(2, recent.Count);

        var ancient = await _catalog.GetSondesAsync(heardWithin: TimeSpan.Zero);
        Assert.Empty(ancient);
    }

    [Fact]
    public async Task ResultsAreOrderedByMostRecentlyHeard()
    {
        await _catalog.RecordAsync(Frame(serial: "OLD"));
        await Task.Delay(1100);
        await _catalog.RecordAsync(Frame(serial: "NEW"));

        var results = await _catalog.GetSondesAsync();

        Assert.Equal("NEW", results[0].SerialNumber);
    }

    [Fact]
    public async Task DuplicateSerialsAreRejectedByTheDatabase()
    {
        _context.Sondes.Add(new Sonde { SerialNumber = "DUP", FirstHeard = DateTimeOffset.UtcNow });
        _context.Sondes.Add(new Sonde { SerialNumber = "DUP", FirstHeard = DateTimeOffset.UtcNow });

        await Assert.ThrowsAsync<DbUpdateException>(() => _context.SaveChangesAsync());
    }

    [Fact]
    public async Task BurstAltitudeCanBeRecorded()
    {
        await _catalog.RecordAsync(Frame());
        await _catalog.SetBurstAltitudeAsync("V1234567", 32_500);

        var sonde = (await _catalog.GetSondesAsync()).Single();
        Assert.Equal(32_500, sonde.BurstAltitudeMeters);
    }

    [Fact]
    public async Task StaleEntriesCanBePruned()
    {
        await _catalog.RecordAsync(Frame(serial: "OLD"));

        var stored = await _context.Sondes.FirstAsync();
        stored.LastHeard = DateTimeOffset.UtcNow.AddDays(-30);
        await _context.SaveChangesAsync();

        var deleted = await _catalog.DeleteOlderThanAsync(TimeSpan.FromDays(7));

        Assert.Equal(1, deleted);
        Assert.Empty(await _catalog.GetSondesAsync());
    }
}

public class DatabaseInitializerTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private StratoTraceDbContext _context = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Filename=:memory:");
        await _connection.OpenAsync();

        _context = new StratoTraceDbContext(
            new DbContextOptionsBuilder<StratoTraceDbContext>().UseSqlite(_connection).Options);
    }

    public async Task DisposeAsync()
    {
        await _context.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task InitializeCreatesSchemaAndSeedsTheFrequencyPlan()
    {
        var initializer = new DatabaseInitializer(_context, NullLogger<DatabaseInitializer>.Instance);
        await initializer.InitializeAsync();

        var plan = await _context.FrequencyPlan.ToListAsync();

        Assert.NotEmpty(plan);
        Assert.Contains(plan, entry => entry.Region == "Europe");
        Assert.Contains(plan, entry => entry.Region == "North America");
        Assert.Contains(plan, entry => entry.FrequencyKhz == 405_000);

        // Everything seeded must sit inside the meteorological aids allocation.
        Assert.All(plan, entry => Assert.InRange(entry.FrequencyKhz, 400_000, 406_000));
    }

    [Fact]
    public async Task InitializeIsIdempotent()
    {
        var initializer = new DatabaseInitializer(_context, NullLogger<DatabaseInitializer>.Instance);

        await initializer.InitializeAsync();
        var first = await _context.FrequencyPlan.CountAsync();

        await initializer.InitializeAsync();
        var second = await _context.FrequencyPlan.CountAsync();

        Assert.Equal(first, second);
    }
}

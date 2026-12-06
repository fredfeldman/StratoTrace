using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Data;

namespace StratoTrace.Data.Tests;

public sealed class SondeHubImporterTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private StratoTraceDbContext _context = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Filename=:memory:");
        await _connection.OpenAsync();
        var options = new DbContextOptionsBuilder<StratoTraceDbContext>()
            .UseSqlite(_connection)
            .Options;
        _context = new StratoTraceDbContext(options);
        await _context.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await _context.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task ImportsObjectShapedStationsAndCachesThePayload()
    {
        var handler = new StubHandler("""
            {
              "10135": { "station_name": "Berlin", "lat": 52.52, "lon": 13.405, "alt": 34, "country": "DE" },
              "invalid": { "station_name": "No coordinates" }
            }
            """);
        using var client = new HttpClient(handler);
        var importer = new SondeHubImporter(_context, client, NullLogger<SondeHubImporter>.Instance);
        var cachePath = Path.Combine(Path.GetTempPath(), $"stratotrace-{Guid.NewGuid():N}.json");

        try
        {
            Assert.Equal(1, await importer.ImportLaunchSitesAsync(cachePath, "https://example.test/stations"));
            var site = await _context.LaunchSites.SingleAsync();
            Assert.Equal("10135", site.StationId);
            Assert.Equal("Berlin", site.Name);
            Assert.True(File.Exists(cachePath));
        }
        finally
        {
            File.Delete(cachePath);
        }
    }

    [Fact]
    public async Task UsesCachedPayloadWhenSondeHubIsUnavailable()
    {
        var handler = new FailingHandler();
        using var client = new HttpClient(handler);
        var importer = new SondeHubImporter(_context, client, NullLogger<SondeHubImporter>.Instance);
        var cachePath = Path.Combine(Path.GetTempPath(), $"stratotrace-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(cachePath, """
            [{ "station_id": "10135", "name": "Berlin", "latitude": 52.52, "longitude": 13.405 }]
            """);

        try
        {
            Assert.Equal(1, await importer.ImportLaunchSitesAsync(cachePath, "https://example.test/stations"));
            Assert.Equal("10135", (await _context.LaunchSites.SingleAsync()).StationId);
        }
        finally
        {
            File.Delete(cachePath);
        }
    }

    private SondeHubImporter Importer(HttpMessageHandler handler) =>
        new(_context, new HttpClient(handler), NullLogger<SondeHubImporter>.Instance);

    private static string TempCachePath() =>
        Path.Combine(Path.GetTempPath(), $"stratotrace-{Guid.NewGuid():N}.json");

    [Fact]
    public async Task ImportsTheSondeHubSitesShape()
    {
        // Shape of https://api.v2.sondehub.org/sites: keyed by station id, position is [lon, lat].
        var importer = Importer(new StubHandler("""
            {
              "10393": { "station": "10393", "station_name": "Lindenberg", "position": [14.1197, 52.2085],
                         "alt": 112, "rs_types": ["41"], "times": ["0000:00:00", "1200:00:00"] },
              "03808": { "station_name": "Camborne", "position": ["-5.3275", "50.2178"], "alt": "88" }
            }
            """));
        var cachePath = TempCachePath();

        try
        {
            Assert.Equal(2, await importer.ImportLaunchSitesAsync(cachePath));
            var lindenberg = await _context.LaunchSites.SingleAsync(site => site.StationId == "10393");
            Assert.Equal("Lindenberg", lindenberg.Name);
            Assert.Equal(52.2085, lindenberg.Latitude, 4);
            Assert.Equal(14.1197, lindenberg.Longitude, 4);
            Assert.Equal(112, lindenberg.AltitudeMeters);

            var camborne = await _context.LaunchSites.SingleAsync(site => site.StationId == "03808");
            Assert.Equal(50.2178, camborne.Latitude, 4);
            Assert.Equal(-5.3275, camborne.Longitude, 4);
            Assert.Equal(88, camborne.AltitudeMeters);
        }
        finally
        {
            File.Delete(cachePath);
        }
    }

    [Fact]
    public async Task NonNumericFieldsSkipOnlyTheAffectedFieldOrRecord()
    {
        var importer = Importer(new StubHandler("""
            {
              "A": { "station_name": "Bad altitude", "lat": 50, "lon": 10, "alt": "unknown" },
              "B": { "station_name": "Bad latitude", "lat": "n/a", "lon": 10 },
              "C": { "station_name": "Bad position", "position": [null, {}] },
              "D": "not an object",
              "E": { "station_name": "Good", "lat": 51, "lon": 11, "alt": 20 }
            }
            """));
        var cachePath = TempCachePath();

        try
        {
            Assert.Equal(2, await importer.ImportLaunchSitesAsync(cachePath));
            var ids = await _context.LaunchSites.Select(site => site.StationId).OrderBy(id => id).ToListAsync();
            Assert.Equal(["A", "E"], ids);
            Assert.Equal(0, (await _context.LaunchSites.SingleAsync(site => site.StationId == "A")).AltitudeMeters);
        }
        finally
        {
            File.Delete(cachePath);
        }
    }

    [Fact]
    public async Task UnusableResponseLeavesTheCacheIntactAndImportsFromIt()
    {
        var cachePath = TempCachePath();
        const string goodCache = """{ "10135": { "station_name": "Berlin", "lat": 52.52, "lon": 13.405 } }""";
        await File.WriteAllTextAsync(cachePath, goodCache);

        try
        {
            foreach (var payload in new[] { "<html>502 Bad Gateway</html>", """{ "message": "Internal error" }""" })
            {
                var importer = Importer(new StubHandler(payload));
                Assert.Equal(1, await importer.ImportLaunchSitesAsync(cachePath));
                Assert.Equal(goodCache, await File.ReadAllTextAsync(cachePath));
            }

            Assert.Equal("10135", (await _context.LaunchSites.SingleAsync()).StationId);
        }
        finally
        {
            File.Delete(cachePath);
        }
    }

    [Fact]
    public async Task DuplicateStationIdsAreDedupedAndRepeatedImportsKeepWorking()
    {
        var payload = """
            [
              { "station_id": "10135", "name": "Berlin old", "latitude": 52.0, "longitude": 13.0 },
              { "station_id": "10135", "name": "Berlin", "latitude": 52.52, "longitude": 13.405 }
            ]
            """;
        var cachePath = TempCachePath();

        try
        {
            for (var run = 0; run < 3; run++)
            {
                _context.ChangeTracker.Clear();
                Assert.Equal(1, await Importer(new StubHandler(payload)).ImportLaunchSitesAsync(cachePath));
            }

            var site = await _context.LaunchSites.SingleAsync();
            Assert.Equal("Berlin", site.Name);
            Assert.Equal(52.52, site.Latitude);
        }
        finally
        {
            File.Delete(cachePath);
        }
    }

    [Fact]
    public async Task DuplicateRowsLeftByOlderVersionsAreMerged()
    {
        _context.LaunchSites.Add(new LaunchSite { Name = "Berlin 1", StationId = "10135", Latitude = 1, Longitude = 1 });
        _context.LaunchSites.Add(new LaunchSite { Name = "Berlin 2", StationId = "10135", Latitude = 2, Longitude = 2 });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var cachePath = TempCachePath();
        try
        {
            var importer = Importer(new StubHandler("""{ "10135": { "station_name": "Berlin", "lat": 52.52, "lon": 13.405 } }"""));
            Assert.Equal(1, await importer.ImportLaunchSitesAsync(cachePath));

            var site = await _context.LaunchSites.SingleAsync();
            Assert.Equal("Berlin", site.Name);
        }
        finally
        {
            File.Delete(cachePath);
        }
    }

    private sealed class StubHandler(string payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(payload),
            });
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("offline"));
    }
}
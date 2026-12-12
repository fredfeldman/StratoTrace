using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Data.SondeHub;

namespace StratoTrace.Data.Tests;

public sealed class ChaseVehicleTests
{
    // Trimmed from a real /listeners/telemetry?duration=30m answer: a fixed station, one with no
    // mobile flag, and two chase cars, one with two reports.
    private const string Sample = """
        {
          "wob199": {"2026-12-12T12:09:30.000Z": {"software_name": "radiosonde_auto_rx", "uploader_callsign": "wob199",
            "uploader_position": [53.071947, -0.769411, 43.0], "mobile": false, "ts": "2026-12-12T12:09:42.419041+00:00"}},
          "xv2b-rdz1": {"2026-12-12T12:19:00.000Z": {"software_name": "rdzTTGOsonde", "uploader_callsign": "xv2b-rdz1",
            "uploader_position": [10.83942, 106.68626, 15], "ts": "2026-12-12T12:19:03.273359+00:00"}},
          "SP7WF_RDZTTGO": {
            "2026-12-12T12:24:00.000Z": {"uploader_callsign": "SP7WF_RDZTTGO", "uploader_position": [51.479476, 21.443395, 140],
              "mobile": true, "ts": "2026-12-12T12:24:09.260463+00:00"},
            "2026-12-12T12:24:30.000Z": {"uploader_callsign": "SP7WF_RDZTTGO", "uploader_position": [51.479399, 21.443596, 134],
              "mobile": true, "ts": "2026-12-12T12:24:39.100000+00:00"}},
          "OK1HGA_T-Beam": {"2026-12-12T12:00:00.000Z": {"uploader_callsign": "OK1HGA_T-Beam",
            "uploader_position": [49.922471, 16.435892, 399], "mobile": true, "ts": "2026-12-12T12:00:18.341769+00:00"}}
        }
        """;

    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 25, 0, TimeSpan.Zero);

    private static ChaseVehicle Car(string callsign, double latitude, double longitude, DateTimeOffset at) =>
        new(callsign, latitude, longitude, 100, at);

    [Fact]
    public void Parse_keeps_only_mobile_uploaders_at_their_latest_report()
    {
        var vehicles = ChaseVehicleParser.Parse(Sample).OrderBy(vehicle => vehicle.Callsign).ToList();

        Assert.Equal(["OK1HGA_T-Beam", "SP7WF_RDZTTGO"], vehicles.Select(vehicle => vehicle.Callsign));
        var car = vehicles[1];
        Assert.Equal(51.479399, car.Latitude, 6);
        Assert.Equal(21.443596, car.Longitude, 6);
        Assert.Equal(134, car.AltitudeMeters);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 12, 24, 39, 100, TimeSpan.Zero), car.LastReported);
    }

    [Fact]
    public void Parse_drops_a_car_whose_latest_report_is_a_fixed_station()
    {
        const string json = """
            {"CAR1": {
              "2026-12-12T12:00:00.000Z": {"uploader_position": [50, 5, 10], "mobile": true, "ts": "2026-12-12T12:00:05Z"},
              "2026-12-12T12:10:00.000Z": {"uploader_position": [50, 5, 10], "mobile": false, "ts": "2026-12-12T12:10:05Z"}}}
            """;

        Assert.Empty(ChaseVehicleParser.Parse(json));
    }

    [Fact]
    public void Parse_uses_the_key_when_callsign_or_ts_is_missing()
    {
        const string json = """
            {"CAR2": {"2026-12-12T12:00:30.000Z": {"uploader_position": ["50.5", "5.25"], "mobile": true}}}
            """;

        var car = Assert.Single(ChaseVehicleParser.Parse(json));
        Assert.Equal("CAR2", car.Callsign);
        Assert.Equal(50.5, car.Latitude);
        Assert.Equal(5.25, car.Longitude);
        Assert.Null(car.AltitudeMeters);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 12, 0, 30, TimeSpan.Zero), car.LastReported);
    }

    [Theory]
    [InlineData("""{"A": {"2026-12-12T12:00:00Z": {"mobile": true}}}""")]
    [InlineData("""{"A": {"2026-12-12T12:00:00Z": {"mobile": true, "uploader_position": null}}}""")]
    [InlineData("""{"A": {"2026-12-12T12:00:00Z": {"mobile": true, "uploader_position": [0, 0, 0]}}}""")]
    [InlineData("""{"A": {"2026-12-12T12:00:00Z": {"mobile": true, "uploader_position": [95, 5, 0]}}}""")]
    [InlineData("""{"A": {"2026-12-12T12:00:00Z": {"mobile": "yes", "uploader_position": [50, 5, 0]}}}""")]
    [InlineData("""{"A": {"not a time": {"mobile": true, "uploader_position": [50, 5, 0]}}}""")]
    [InlineData("""{"A": [1, 2, 3]}""")]
    [InlineData("""[]""")]
    [InlineData("Duration must be either 3d, 1d, 12h, 6h, 3h, 1h, 30m, 1m, 15s or 0")]
    [InlineData("")]
    public void Parse_skips_unusable_entries_without_throwing(string json) =>
        Assert.Empty(ChaseVehicleParser.Parse(json));

    [Fact]
    public void Near_keeps_cars_within_the_radius_of_any_search_point()
    {
        var tracker = new ChaseVehicleTracker { RadiusMeters = 50_000 };
        tracker.Update([
            Car("HOME", 52.05, 5.05, Now),       // a few km from the station
            Car("SONDE", 48.02, 9.0, Now),       // a few km from the sonde
            Car("FAR", 40.0, -3.0, Now),         // hundreds of km from both
        ]);

        var near = tracker.Near(
            [new ChaseSearchPoint(52.0, 5.0), new ChaseSearchPoint(48.0, 9.0)], Now);

        Assert.Equal(["HOME", "SONDE"], near.Select(vehicle => vehicle.Callsign));
    }

    [Fact]
    public void Near_shows_nothing_without_a_search_point()
    {
        var tracker = new ChaseVehicleTracker();
        tracker.Update([Car("A", 52, 5, Now)]);

        Assert.Empty(tracker.Near([], Now));
    }

    [Fact]
    public void Cars_that_stop_reporting_are_dropped()
    {
        var tracker = new ChaseVehicleTracker { MaxAge = TimeSpan.FromMinutes(10) };
        tracker.Update([Car("FRESH", 52, 5, Now - TimeSpan.FromMinutes(2)), Car("STALE", 52, 5, Now - TimeSpan.FromMinutes(11))]);
        ChaseSearchPoint[] here = [new(52, 5)];

        // Not drawn once too old, even before it is expired.
        Assert.Equal(["FRESH"], tracker.Near(here, Now).Select(vehicle => vehicle.Callsign));

        tracker.Expire(Now);
        Assert.Equal(1, tracker.Count);

        // A failed poll brings no news, so the remaining car ages out too.
        tracker.Expire(Now + TimeSpan.FromMinutes(9));
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public void Update_keeps_the_newest_report_and_ignores_callsign_case()
    {
        var tracker = new ChaseVehicleTracker();
        tracker.Update([Car("car1", 52.1, 5.1, Now)]);
        tracker.Update([Car("CAR1", 52.0, 5.0, Now - TimeSpan.FromMinutes(1))]);

        var car = Assert.Single(tracker.Near([new ChaseSearchPoint(52, 5)], Now));
        Assert.Equal(52.1, car.Latitude);

        tracker.Update([Car("CAR1", 52.2, 5.2, Now + TimeSpan.FromSeconds(30))]);
        car = Assert.Single(tracker.Near([new ChaseSearchPoint(52, 5)], Now + TimeSpan.FromSeconds(30)));
        Assert.Equal(52.2, car.Latitude);
    }

    [Fact]
    public async Task Fetch_reads_cars_with_a_get_and_sends_nothing()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Sample, Encoding.UTF8, "application/json"),
        });
        await using var feed = Feed(handler);

        var fetch = await feed.FetchAsync();

        Assert.True(fetch.Succeeded);
        Assert.Equal(2, fetch.Vehicles!.Count);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Null(request.Content);
        Assert.Equal("/listeners/telemetry", request.RequestUri!.AbsolutePath);
        Assert.Equal("?duration=30m", request.RequestUri.Query);
        Assert.Contains("StratoTrace", request.Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task Fetch_reports_a_server_error_as_a_short_note()
    {
        await using var feed = Feed(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)));

        var fetch = await feed.FetchAsync();

        Assert.False(fetch.Succeeded);
        Assert.Equal("SondeHub answered 502", fetch.Error);
    }

    [Fact]
    public async Task Fetch_reports_no_network_as_a_short_note()
    {
        await using var feed = Feed(new StubHandler(_ => throw new HttpRequestException("No such host is known.")));

        var fetch = await feed.FetchAsync();

        Assert.False(fetch.Succeeded);
        Assert.Equal("Can't reach SondeHub", fetch.Error);
    }

    [Fact]
    public async Task Enabling_polls_straight_away_and_disabling_stops()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        await using var feed = Feed(handler);
        var fetched = new TaskCompletionSource<ChaseVehicleFetch>(TaskCreationOptions.RunContinuationsAsynchronously);
        feed.Fetched += (_, fetch) => fetched.TrySetResult(fetch);

        feed.SetEnabled(true);
        var first = await fetched.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(first.Succeeded);
        Assert.True(feed.IsEnabled);
        feed.SetEnabled(false);
        Assert.False(feed.IsEnabled);
    }

    private static ChaseVehicleFeed Feed(StubHandler handler) =>
        new(new HttpClient(handler), NullLogger<ChaseVehicleFeed>.Instance, "StratoTrace/9.9.9");

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }
}

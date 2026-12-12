using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;
using StratoTrace.Data.AeroHub;

namespace StratoTrace.Data.Tests;

public sealed class AeroHubSondeFeedTests : IAsyncLifetime
{
    private readonly AeroHubSondeFeed _feed = new(NullLogger<AeroHubSondeFeed>.Instance, "9.9.9");
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public async Task InitializeAsync() => await _feed.ConfigureAsync(enabled: true, port: 0, allowNetwork: false);

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _feed.DisposeAsync();
    }

    private Uri Url(string path) => new($"http://127.0.0.1:{_feed.Port}{path}");

    private static SondeTelemetry Frame(string serial = "S1720982", int frame = 100, double altitude = 1200, double vertical = 5) => new()
    {
        Type = SondeType.Rs41,
        SerialNumber = serial,
        FrameNumber = frame,
        Timestamp = DateTimeOffset.UtcNow,
        Latitude = 33.2,
        Longitude = -96.6,
        AltitudeMeters = altitude,
        VerticalVelocity = vertical,
        HorizontalVelocity = 7.5,
        Heading = 90,
        SatelliteCount = 9,
        TemperatureCelsius = 12.5,
        RelativeHumidity = 40,
        PressureHpa = 870,
        BatteryVolts = 2.9,
        Subtype = "RS41-SG",
        TransmitFrequencyMhz = 405.81,
    };

    [Fact]
    public async Task Snapshot_returns_latest_frame_per_sonde_in_aerohub_format()
    {
        _feed.Publish(Frame(frame: 100), 405.8105);
        _feed.Publish(Frame(frame: 101, altitude: 1210), 405.8105);
        _feed.Publish(Frame(serial: "T1234567", frame: 5), 403.0);

        var json = await _http.GetStringAsync(Url(AeroHubSondeFeed.SnapshotPath));
        using var document = JsonDocument.Parse(json);
        var items = document.RootElement.EnumerateArray().ToArray();

        Assert.Equal(2, items.Length);
        var first = items[0];
        Assert.Equal("S1720982", first.GetProperty("serial").GetString());
        Assert.Equal("RS41-SG", first.GetProperty("sondeType").GetString());
        Assert.Equal(101, first.GetProperty("frameSequence").GetInt32());
        Assert.Equal(1210, first.GetProperty("altitudeMeters").GetDouble());
        Assert.Equal(5, first.GetProperty("ascentRateMetersPerSecond").GetDouble());
        Assert.Equal(40, first.GetProperty("humidityPercent").GetDouble());
        Assert.Equal(405.81, first.GetProperty("frequencyMHz").GetDouble());
        Assert.True(first.GetProperty("crcValid").GetBoolean());
        Assert.False(first.GetProperty("burstKill").GetBoolean());
        Assert.Equal("StratoTrace", first.GetProperty("sourceApp").GetString());
        Assert.Equal("9.9.9", first.GetProperty("sourceVersion").GetString());
        Assert.Equal(AeroHubSondeFeed.SourceFormat, first.GetProperty("sourceFormat").GetString());
        Assert.True(first.TryGetProperty("originalTimestampUtc", out _));
        Assert.False(first.TryGetProperty("rssi", out _));
    }

    [Fact]
    public async Task Replayed_frames_and_frames_without_a_position_are_not_shared()
    {
        _feed.Publish(Frame() with { IsReplayed = true }, 405.8);
        _feed.Publish(Frame(serial: "NOFIX") with { Latitude = 0, Longitude = 0 }, 405.8);

        var json = await _http.GetStringAsync(Url(AeroHubSondeFeed.SnapshotPath));

        Assert.Equal("[]", json);
        Assert.Equal(0, _feed.FramesPublished);
    }

    [Fact]
    public void Burst_is_reported_once_the_sonde_falls_well_below_its_highest_point()
    {
        _feed.Publish(Frame(frame: 1, altitude: 30000, vertical: 5), 405.8);
        _feed.Publish(Frame(frame: 2, altitude: 29900, vertical: -20), 405.8);
        Assert.False(_feed.GetSnapshot().Single().BurstKill);

        _feed.Publish(Frame(frame: 3, altitude: 29500, vertical: -30), 405.8);
        Assert.True(_feed.GetSnapshot().Single().BurstKill);

        // It stays burst even if a gust briefly lifts it.
        _feed.Publish(Frame(frame: 4, altitude: 29400, vertical: 1), 405.8);
        Assert.True(_feed.GetSnapshot().Single().BurstKill);
    }

    [Fact]
    public async Task Event_stream_sends_each_new_frame_as_a_sonde_event()
    {
        using var response = await _http.GetAsync(Url(AeroHubSondeFeed.EventsPath), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8);

        await WaitUntilAsync(() => _feed.ClientCount == 1);
        _feed.Publish(Frame(frame: 77), 405.8);

        string? eventName = null;
        string? data = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (data is null)
        {
            var line = await reader.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException();
            if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                eventName = line[7..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data = line[6..];
            }
        }

        Assert.Equal("sonde", eventName);
        using var document = JsonDocument.Parse(data);
        Assert.Equal(77, document.RootElement.GetProperty("frameSequence").GetInt32());
    }

    [Fact]
    public async Task Unknown_paths_and_writes_are_refused()
    {
        using var missing = await _http.GetAsync(Url("/nothing"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        using var post = await _http.PostAsync(Url(AeroHubSondeFeed.SnapshotPath), new StringContent("{}"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        Assert.False(post.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task A_port_in_use_is_reported_and_the_feed_can_be_stopped()
    {
        await using var second = new AeroHubSondeFeed(NullLogger<AeroHubSondeFeed>.Instance, "1");
        await second.ConfigureAsync(enabled: true, port: _feed.Port, allowNetwork: false);

        Assert.False(second.IsRunning);
        Assert.Contains("already in use", second.LastError);

        await _feed.ConfigureAsync(enabled: false, port: _feed.Port, allowNetwork: false);
        Assert.False(_feed.IsRunning);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => _http.GetAsync(Url("/")));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException();
            }

            await Task.Delay(20);
        }
    }
}

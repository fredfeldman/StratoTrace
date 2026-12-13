using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;
using StratoTrace.Data.SondeHub;

namespace StratoTrace.Data.Tests;

public sealed class SondeHubUploaderTests : IDisposable
{
    private readonly string _logDirectory = Path.Combine(Path.GetTempPath(), $"stratotrace-sondehub-{Guid.NewGuid():N}");

    private static readonly SondeHubStation Station = new()
    {
        SoftwareName = "StratoTrace",
        SoftwareVersion = "1.0.0",
        Callsign = "N0CALL",
        Position = (33.1, -96.7, 180),
        TestMode = true,
    };

    /// <summary>Test mode off: the station listing is only sent then.</summary>
    private static readonly SondeHubStation LiveStation = Station with { TestMode = false };

    /// <summary>Records every request and answers with the queued status codes (200 when empty).</summary>
    private sealed class FakeHandler : HttpMessageHandler
    {
        public Queue<HttpStatusCode> Responses { get; } = new();

        public string ResponseBody { get; set; } = string.Empty;

        public List<(HttpMethod Method, Uri Uri, string Body, string? Encoding, DateTimeOffset? Date)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var bytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            var encoding = request.Content.Headers.ContentEncoding.FirstOrDefault();
            var body = encoding == "gzip"
                ? new StreamReader(new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress)).ReadToEnd()
                : Encoding.UTF8.GetString(bytes);

            Requests.Add((request.Method, request.RequestUri!, body, encoding, request.Headers.Date));

            var code = Responses.Count > 0 ? Responses.Dequeue() : HttpStatusCode.OK;
            return new HttpResponseMessage(code) { Content = new StringContent(ResponseBody) };
        }
    }

    private static SondeTelemetry Frame(int number) => new()
    {
        Type = SondeType.Rs41,
        SerialNumber = "S1720982",
        FrameNumber = number,
        Timestamp = DateTimeOffset.UtcNow.AddSeconds(-1),
        Latitude = 33.2,
        Longitude = -96.5,
        AltitudeMeters = 10_000,
        SatelliteCount = 8,
    };

    private SondeHubUploader Create(FakeHandler handler) =>
        new(new HttpClient(handler), NullLogger<SondeHubUploader>.Instance, _logDirectory, startLoop: false);

    [Fact]
    public async Task QueuedFrames_GoUpAsOneGzippedBatch_ThenTheStationListing()
    {
        var handler = new FakeHandler();
        await using var uploader = Create(handler);
        uploader.Configure(enabled: true, shareStation: true, LiveStation);

        uploader.Enqueue(Frame(1), 404.8);
        uploader.Enqueue(Frame(2), 404.8);
        await uploader.FlushAsync();

        Assert.Equal(2, handler.Requests.Count);

        var telemetry = handler.Requests[0];
        Assert.Equal(HttpMethod.Put, telemetry.Method);
        Assert.Equal(SondeHubUploader.TelemetryEndpoint, telemetry.Uri);
        Assert.Equal("gzip", telemetry.Encoding);
        Assert.NotNull(telemetry.Date);
        var batch = Assert.IsType<JsonArray>(JsonNode.Parse(telemetry.Body));
        Assert.Equal(2, batch.Count);
        Assert.Equal(1, (int?)batch[0]!["frame"]);

        Assert.Equal(SondeHubUploader.ListenerEndpoint, handler.Requests[1].Uri);
        Assert.Equal(2, uploader.FramesUploaded);
        Assert.True(uploader.LastStatus!.Succeeded);
    }

    [Fact]
    public async Task SendingSwitchedOff_LogsFramesButSendsNothing()
    {
        var handler = new FakeHandler();
        await using var uploader = new SondeHubUploader(
            new HttpClient(handler), NullLogger<SondeHubUploader>.Instance, _logDirectory, startLoop: false, sendToSondeHub: false);
        uploader.Configure(enabled: true, shareStation: true, LiveStation);

        uploader.Enqueue(Frame(1), 404.8);
        uploader.Enqueue(Frame(2), 404.8);
        await uploader.FlushAsync();

        // Neither the frames nor the station listing go to SondeHub, but the frames are logged.
        Assert.Empty(handler.Requests);
        Assert.False(uploader.SendsToSondeHub);
        Assert.Equal(2, uploader.FramesLogged);
        Assert.Equal(0, uploader.FramesUploaded);
        var log = Assert.Single(Directory.GetFiles(_logDirectory, "sondehub-*.jsonl"));
        Assert.Equal(2, File.ReadAllLines(log).Length);
    }

    [Fact]
    public async Task EveryBatch_IsAppendedToThePayloadLog()
    {
        var handler = new FakeHandler();
        await using var uploader = Create(handler);
        uploader.Configure(true, true, Station);

        uploader.Enqueue(Frame(1), null);
        await uploader.FlushAsync();

        var log = Assert.Single(Directory.GetFiles(_logDirectory, "sondehub-*.jsonl"));
        var line = Assert.Single(File.ReadAllLines(log));
        Assert.Equal("S1720982", (string?)JsonNode.Parse(line)!["serial"]);
    }

    [Fact]
    public async Task Disabled_OrNoCallsign_SendsNothing()
    {
        var handler = new FakeHandler();
        await using var uploader = Create(handler);

        uploader.Configure(enabled: false, shareStation: true, Station);
        uploader.Enqueue(Frame(1), null);
        await uploader.FlushAsync();

        uploader.Configure(enabled: true, shareStation: true, Station with { Callsign = "  " });
        uploader.Enqueue(Frame(2), null);
        await uploader.FlushAsync();

        Assert.Empty(handler.Requests);
        Assert.False(uploader.IsEnabled);
    }

    [Fact]
    public async Task ServerErrors_AreRetried()
    {
        var handler = new FakeHandler();
        handler.Responses.Enqueue(HttpStatusCode.InternalServerError);
        handler.Responses.Enqueue(HttpStatusCode.OK);
        await using var uploader = Create(handler);
        uploader.Configure(true, shareStation: true, Station);

        uploader.Enqueue(Frame(1), null);
        await uploader.FlushAsync();

        Assert.Equal(2, handler.Requests.Count(r => r.Uri == SondeHubUploader.TelemetryEndpoint));
        Assert.Equal(1, uploader.FramesUploaded);
    }

    [Fact]
    public async Task ClientErrors_AreNotRetried_AndTheReasonIsReported()
    {
        var handler = new FakeHandler
        {
            ResponseBody = """{"message":"some or all payloads could not be processed","errors":[{"error_message":"Software not allowed"}]}""",
        };
        handler.Responses.Enqueue(HttpStatusCode.BadRequest);
        await using var uploader = Create(handler);
        uploader.Configure(true, shareStation: true, Station);

        uploader.Enqueue(Frame(1), null);
        await uploader.FlushAsync();

        Assert.Single(handler.Requests, r => r.Uri == SondeHubUploader.TelemetryEndpoint);
        Assert.False(uploader.LastStatus!.Succeeded);
        Assert.Contains("Software not allowed", uploader.LastStatus.Message);
        Assert.Equal(0, uploader.FramesUploaded);
    }

    [Fact]
    public async Task AcceptedStatusWithAnErrorPerFrame_CountsAsRefused()
    {
        // What SondeHub actually returns for software it does not know yet: 202 with errors.
        var handler = new FakeHandler
        {
            ResponseBody = """{"message":"some or all payloads could not be processed","errors":[{"error_message":"This software is unknown to us!"},{"error_message":"This software is unknown to us!"}]}""",
        };
        handler.Responses.Enqueue(HttpStatusCode.Accepted);
        await using var uploader = Create(handler);
        uploader.Configure(true, shareStation: true, Station);

        uploader.Enqueue(Frame(1), null);
        uploader.Enqueue(Frame(2), null);
        await uploader.FlushAsync();

        Assert.Equal(0, uploader.FramesUploaded);
        Assert.False(uploader.LastStatus!.Succeeded);
        Assert.Contains("refused 2 of 2", uploader.LastStatus.Message);
        Assert.Contains("unknown to us", uploader.LastStatus.Message);
    }

    [Fact]
    public async Task ReplayedFrames_AreNeverUploaded()
    {
        var handler = new FakeHandler();
        await using var uploader = Create(handler);
        uploader.Configure(true, shareStation: true, Station);

        uploader.Enqueue(Frame(1) with { IsReplayed = true }, null);
        await uploader.FlushAsync();

        Assert.DoesNotContain(handler.Requests, r => r.Uri == SondeHubUploader.TelemetryEndpoint);
        Assert.Equal(0, uploader.FramesUploaded);
    }

    [Fact]
    public async Task NotSharingTheStation_RegistersTheCallsignWithoutAPosition()
    {
        var handler = new FakeHandler();
        await using var uploader = Create(handler);
        uploader.Configure(true, shareStation: false, LiveStation);

        await uploader.FlushAsync();

        var listener = Assert.Single(handler.Requests);
        Assert.Null(JsonNode.Parse(listener.Body)!["uploader_position"]);
    }

    [Fact]
    public async Task StationListing_IsNotResentUntilItIsDue()
    {
        var handler = new FakeHandler();
        await using var uploader = Create(handler);
        uploader.Configure(true, true, LiveStation);

        await uploader.FlushAsync();
        await uploader.FlushAsync();

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task TestMode_DoesNotListTheStation()
    {
        // The listing has no test flag, so it would publish the user's position for real.
        var handler = new FakeHandler();
        await using var uploader = Create(handler);
        uploader.Configure(true, shareStation: true, Station);

        uploader.Enqueue(Frame(1), null);
        await uploader.FlushAsync();

        Assert.DoesNotContain(handler.Requests, r => r.Uri == SondeHubUploader.ListenerEndpoint);
        Assert.Single(handler.Requests, r => r.Uri == SondeHubUploader.TelemetryEndpoint);
    }

    [Fact]
    public async Task ARefusedStationListing_IsReported()
    {
        var handler = new FakeHandler { ResponseBody = """{"message":"bad position"}""" };
        handler.Responses.Enqueue(HttpStatusCode.BadRequest);
        await using var uploader = Create(handler);
        uploader.Configure(true, true, LiveStation);

        await uploader.FlushAsync();

        Assert.False(uploader.LastStatus!.Succeeded);
        Assert.Contains("bad position", uploader.LastStatus.Message);
    }

    [Fact]
    public async Task HeldBackFrames_SayWhy()
    {
        // With every frame held back no upload happens, so this is the only sign of the cause.
        var handler = new FakeHandler();
        await using var uploader = Create(handler);
        uploader.Configure(true, true, Station);
        var raised = 0;
        uploader.CountsChanged += (_, _) => raised++;

        uploader.Enqueue(Frame(1) with { IsEncrypted = true }, null);

        Assert.Equal(1, raised);
        Assert.False(string.IsNullOrWhiteSpace(uploader.LastHeldBackReason));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task HeldBackFrames_AreCountedNotSent()
    {
        var handler = new FakeHandler();
        await using var uploader = Create(handler);
        uploader.Configure(true, true, Station);

        uploader.Enqueue(Frame(1) with { IsEncrypted = true }, null);
        await uploader.FlushAsync();

        Assert.Equal(1, uploader.FramesRejected);
        Assert.DoesNotContain(handler.Requests, r => r.Uri == SondeHubUploader.TelemetryEndpoint);
    }

    public void Dispose()
    {
        if (Directory.Exists(_logDirectory))
        {
            Directory.Delete(_logDirectory, recursive: true);
        }
    }
}

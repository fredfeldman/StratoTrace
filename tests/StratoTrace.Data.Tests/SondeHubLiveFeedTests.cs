using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Data.SondeHub;

namespace StratoTrace.Data.Tests;

/// <summary>
/// SondeHub's live feed: the MQTT packets, the batch-listener messages, and the chase-car feed
/// following it against a stand-in SondeHub server on a local websocket.
/// </summary>
public sealed class SondeHubLiveFeedTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    // Trimmed from real batch-listener messages: a fixed station, a chase car, and a report with
    // no position.
    private const string Batch = """
        [{"mobile": false, "software_name": "rtlsdr_multisonde_go", "uploader_callsign": "jii_multi",
          "uploader_position": [61.493787, 23.871254, 100], "ts": "2026-12-13T14:18:44.776332+00:00"},
         {"software_name": "rdzTTGOsonde", "uploader_callsign": "MOBIL DZTTGO", "uploader_position": [53.608591, 9.450307, 9],
          "mobile": true, "ts": "2026-12-13T14:18:44.972936+00:00"},
         {"software_name": "rdzTTGOsonde", "uploader_callsign": "SP7WF_RDZTTGO", "ts": "2026-12-13T14:18:47.587649+00:00"}]
        """;

    [Fact]
    public void ParseBatch_keeps_only_the_chase_cars()
    {
        var car = Assert.Single(ChaseVehicleParser.ParseBatch(Batch, DateTimeOffset.UnixEpoch));

        Assert.Equal("MOBIL DZTTGO", car.Callsign);
        Assert.Equal(53.608591, car.Latitude);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 14, 18, 44, 972, TimeSpan.Zero), car.LastReported, TimeSpan.FromMilliseconds(1));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("42")]
    [InlineData("[1, \"x\", null]")]
    public void ParseBatch_skips_anything_unusable(string json) =>
        Assert.Empty(ChaseVehicleParser.ParseBatch(json, DateTimeOffset.UnixEpoch));

    [Fact]
    public void Connect_asks_for_mqtt_311_with_a_clean_session_and_the_keepalive()
    {
        var packet = MqttPackets.Connect("StratoTrace-ab", TimeSpan.FromSeconds(60));

        Assert.Equal(0x10, packet[0]);
        Assert.Equal(packet.Length - 2, packet[1]);
        Assert.Equal("MQTT", Encoding.ASCII.GetString(packet, 4, 4));
        Assert.Equal(4, packet[8]);        // protocol level 4 = 3.1.1
        Assert.Equal(0x02, packet[9]);     // clean session only: no will, no login
        Assert.Equal(60, (packet[10] << 8) | packet[11]);
        Assert.Equal("StratoTrace-ab", Encoding.ASCII.GetString(packet, 14, 14));
    }

    [Fact]
    public void Reader_joins_split_packets_and_splits_joined_ones()
    {
        var first = MqttPackets.Packet(0x30, [0, 1, (byte)'t', .. Encoding.ASCII.GetBytes("hello")]);
        var big = MqttPackets.Packet(0x30, [0, 1, (byte)'t', .. new byte[300]]); // two-byte length
        byte[] stream = [.. first, .. big];
        var reader = new MqttPacketReader();

        var packets = new List<byte[]>();
        foreach (var piece in stream.Chunk(7))
        {
            reader.Append(piece);
            while (reader.TryRead(out var type, out _, out var body))
            {
                Assert.Equal(MqttPackets.Publish, type);
                packets.Add(body);
            }
        }

        Assert.Equal(2, packets.Count);
        Assert.Equal("hello", Encoding.ASCII.GetString(MqttPackets.ReadPublish(0, packets[0]).Payload.Span));
        Assert.Equal(300, MqttPackets.ReadPublish(0, packets[1]).Payload.Length);
    }

    [Fact]
    public void Reader_refuses_a_huge_packet_rather_than_buffering_it()
    {
        var reader = new MqttPacketReader();
        reader.Append([0x30, 0xFF, 0xFF, 0xFF, 0x7F]);

        Assert.Throws<InvalidDataException>(() => reader.TryRead(out _, out _, out _));
    }

    [Fact]
    public void ReadPublish_skips_the_packet_id_of_qos_1()
    {
        byte[] body = [0, 5, .. Encoding.ASCII.GetBytes("batch"), 0, 7, .. Encoding.ASCII.GetBytes("[]")];

        var (topic, payload) = MqttPackets.ReadPublish(0x02, body);

        Assert.Equal("batch", topic);
        Assert.Equal("[]", Encoding.ASCII.GetString(payload.Span));
    }

    [Fact]
    public async Task Feed_asks_for_history_once_then_follows_the_live_feed_and_reconnects()
    {
        await using var server = new FakeSondeHub();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/listeners/telemetry" => Ok("{}"),
            "/sondes/websocket" => Ok("wss://ws-reader.example/"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        await using var feed = new ChaseVehicleFeed(
            new HttpClient(handler), NullLogger<ChaseVehicleFeed>.Instance, "StratoTrace/9.9.9",
            connect: server.ConnectAsync)
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(100),
        };

        var cars = new TaskCompletionSource<ChaseVehicleFetch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropped = new TaskCompletionSource<ChaseVehicleFetch>(TaskCreationOptions.RunContinuationsAsynchronously);
        feed.Fetched += (_, fetch) =>
        {
            if (fetch.Vehicles is { Count: > 0 })
            {
                cars.TrySetResult(fetch);
            }
            else if (!fetch.Succeeded)
            {
                dropped.TrySetResult(fetch);
            }
        };

        feed.SetEnabled(true);

        // The first session: subscribe, then a batch with one chase car in it.
        var session = await server.NextSessionAsync().WaitAsync(TestTimeout);
        Assert.StartsWith("StratoTrace-", session.ClientId);
        Assert.Equal(["batch-listener"], session.Topics);
        await session.PublishAsync("batch-listener", Batch);
        var car = Assert.Single((await cars.Task.WaitAsync(TestTimeout)).Vehicles!);
        Assert.Equal("MOBIL DZTTGO", car.Callsign);

        // SondeHub drops the link: the feed says so and comes back with a fresh address.
        await session.CloseAsync();
        var note = await dropped.Task.WaitAsync(TestTimeout);
        Assert.Contains("Trying again in", note.Error);
        await server.NextSessionAsync().WaitAsync(TestTimeout);

        feed.SetEnabled(false);

        // History was asked for once, not polled; the live address before each connection.
        Assert.Equal(1, handler.Requests.Count(request => request.RequestUri!.AbsolutePath == "/listeners/telemetry"));
        Assert.Equal(2, handler.Requests.Count(request => request.RequestUri!.AbsolutePath == "/sondes/websocket"));
        Assert.All(handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public async Task A_link_that_goes_quiet_is_dropped()
    {
        await using var server = new FakeSondeHub { AnswerPings = false };
        using var socket = await server.ConnectAsync(new Uri("wss://ws-reader.example/"), CancellationToken.None);

        var run = MqttSubscriber.RunAsync(
            socket, "StratoTrace-test", ["batch-listener"], (_, _) => { }, TimeSpan.FromSeconds(1),
            TimeProvider.System, CancellationToken.None);

        await Assert.ThrowsAsync<TimeoutException>(() => run.WaitAsync(TestTimeout));
    }

    private static HttpResponseMessage Ok(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private readonly List<HttpRequestMessage> _requests = [];

        public IReadOnlyList<HttpRequestMessage> Requests
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests];
                }
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_requests)
            {
                _requests.Add(request);
            }

            return Task.FromResult(respond(request));
        }
    }

    /// <summary>
    /// Stands in for SondeHub's MQTT broker: each connection is a websocket over a local TCP pair.
    /// It answers CONNECT, SUBSCRIBE and (unless told not to) PINGREQ, and lets the test publish.
    /// </summary>
    private sealed class FakeSondeHub : IAsyncDisposable
    {
        private readonly System.Threading.Channels.Channel<Session> _sessions =
            System.Threading.Channels.Channel.CreateUnbounded<Session>();

        private readonly List<IDisposable> _owned = [];

        public bool AnswerPings { get; init; } = true;

        public async Task<WebSocket> ConnectAsync(Uri url, CancellationToken cancellationToken)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, cancellationToken);
            var accepted = await listener.AcceptTcpClientAsync(cancellationToken);
            listener.Stop();

            var serverSocket = WebSocket.CreateFromStream(accepted.GetStream(),
                new WebSocketCreationOptions { IsServer = true, SubProtocol = "mqtt", KeepAliveInterval = TimeSpan.Zero });
            var clientSocket = WebSocket.CreateFromStream(client.GetStream(),
                new WebSocketCreationOptions { IsServer = false, SubProtocol = "mqtt", KeepAliveInterval = TimeSpan.Zero });
            lock (_owned)
            {
                _owned.AddRange([client, accepted, serverSocket]);
            }

            _ = Task.Run(() => ServeAsync(serverSocket), CancellationToken.None);
            return clientSocket;
        }

        public Task<Session> NextSessionAsync() => _sessions.Reader.ReadAsync().AsTask();

        private async Task ServeAsync(WebSocket socket)
        {
            var reader = new MqttPacketReader();
            var buffer = new byte[4096];
            string? clientId = null;
            try
            {
                while (socket.State == WebSocketState.Open)
                {
                    var received = await socket.ReceiveAsync(buffer, CancellationToken.None);
                    if (received.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    reader.Append(buffer.AsSpan(0, received.Count));
                    while (reader.TryRead(out var type, out _, out var body))
                    {
                        switch (type)
                        {
                            case 1: // CONNECT
                                var nameLength = (body[10] << 8) | body[11];
                                clientId = Encoding.UTF8.GetString(body, 12, nameLength);
                                await SendAsync(socket, [0x20, 2, 0, 0]);
                                break;

                            case 8: // SUBSCRIBE
                                var topics = new List<string>();
                                for (var at = 2; at < body.Length;)
                                {
                                    var length = (body[at] << 8) | body[at + 1];
                                    topics.Add(Encoding.UTF8.GetString(body, at + 2, length));
                                    at += 2 + length + 1;
                                }

                                await SendAsync(socket, [0x90, 3, body[0], body[1], 0]);
                                await _sessions.Writer.WriteAsync(new Session(socket, clientId!, topics));
                                break;

                            case 12 when AnswerPings: // PINGREQ
                                await SendAsync(socket, [0xD0, 0]);
                                break;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }

        private static Task SendAsync(WebSocket socket, byte[] packet) =>
            socket.SendAsync(packet, WebSocketMessageType.Binary, true, CancellationToken.None);

        public ValueTask DisposeAsync()
        {
            lock (_owned)
            {
                foreach (var item in _owned)
                {
                    item.Dispose();
                }
            }

            return ValueTask.CompletedTask;
        }

        public sealed record Session(WebSocket Socket, string ClientId, IReadOnlyList<string> Topics)
        {
            public Task PublishAsync(string topic, string json)
            {
                var topicBytes = Encoding.UTF8.GetBytes(topic);
                byte[] body = [(byte)(topicBytes.Length >> 8), (byte)topicBytes.Length, .. topicBytes, .. Encoding.UTF8.GetBytes(json)];
                return Socket.SendAsync(MqttPackets.Packet(0x30, body), WebSocketMessageType.Binary, true, CancellationToken.None);
            }

            public Task CloseAsync() =>
                Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        }
    }
}

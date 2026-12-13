using System.Net;
using System.Net.Sockets;
using StratoTrace.Rotator;
using Xunit;

namespace StratoTrace.Rotator.Tests;

public sealed class HamlibRotatorClientTests
{
    /// <summary>Minimal rotctld: records each command line and answers with a reply per line.</summary>
    private sealed class FakeRotctld : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public FakeRotctld() => _listener.Start();

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public List<string> Received { get; } = [];

        /// <summary>Accepts one connection and serves it until the client closes it.</summary>
        public async Task<int> ServeOneAsync(Func<string, string?> reply)
        {
            using var connection = await _listener.AcceptTcpClientAsync();
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { NewLine = "\n", AutoFlush = true };

            var served = 0;
            try
            {
                while (await reader.ReadLineAsync() is { } line)
                {
                    lock (Received)
                    {
                        Received.Add(line);
                    }

                    served++;
                    if (reply(line) is { } answer)
                    {
                        await writer.WriteLineAsync(answer);
                    }
                }
            }
            catch (IOException)
            {
                // Client reset the connection: also counts as closed.
            }

            return served;
        }

        public void Dispose() => _listener.Stop();
    }

    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task SendsHamlibPositionAndParkCommands()
    {
        using var rotctld = new FakeRotctld();
        var serving = rotctld.ServeOneAsync(_ => "RPRT 0");

        await using (var client = new HamlibRotatorClient(port: rotctld.Port))
        {
            await client.ConnectAsync();
            await client.SetPositionAsync(new RotatorPosition(123.456, 12.3));
            await client.ParkAsync();
        }

        await serving.WaitAsync(TestTimeout);
        Assert.Equal(["P 123.46 12.30", "P 0.00 0.00"], rotctld.Received);
    }

    [Fact]
    public async Task ReadsEveryReplySoTheReceiveBufferNeverFills()
    {
        using var rotctld = new FakeRotctld();
        // A fat reply per command: unread, ~4 MB of replies would fill the socket buffers.
        var padding = new string('x', 4_000);
        var serving = rotctld.ServeOneAsync(_ => padding + "\nRPRT 0");

        await using (var client = new HamlibRotatorClient(port: rotctld.Port, responseTimeout: TestTimeout))
        {
            await client.ConnectAsync();
            for (var i = 0; i < 1_000; i++)
            {
                await client.SetPositionAsync(new RotatorPosition(i % 360, 10)).WaitAsync(TestTimeout);
            }
        }

        Assert.Equal(1_000, await serving.WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task NonZeroReplyCodeIsReportedAsAnError()
    {
        using var rotctld = new FakeRotctld();
        _ = rotctld.ServeOneAsync(_ => "RPRT -9");

        await using var client = new HamlibRotatorClient(port: rotctld.Port);
        await client.ConnectAsync();

        var error = await Assert.ThrowsAsync<HamlibRotatorException>(
            () => client.SetPositionAsync(new RotatorPosition(10, 10)));
        Assert.Equal(-9, error.Code);
        // A well-formed error reply leaves the protocol in step, so the link stays up.
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task PositionIsClampedToTheConfiguredLimits()
    {
        using var rotctld = new FakeRotctld();
        var serving = rotctld.ServeOneAsync(_ => "RPRT 0");

        await using (var client = new HamlibRotatorClient(
            port: rotctld.Port, limits: new RotatorLimits(10, 350, 5, 80)))
        {
            await client.ConnectAsync();
            await client.SetPositionAsync(new RotatorPosition(2, 100));
            await client.SetPositionAsync(new RotatorPosition(355, 20));
        }

        await serving.WaitAsync(TestTimeout);
        Assert.Equal(["P 10.00 80.00", "P 350.00 20.00"], rotctld.Received);
    }

    [Fact]
    public async Task DefaultLimitsNeverSendNegativeElevation()
    {
        using var rotctld = new FakeRotctld();
        var serving = rotctld.ServeOneAsync(_ => "RPRT 0");

        await using (var client = new HamlibRotatorClient(port: rotctld.Port))
        {
            Assert.Equal(RotatorLimits.FullRange, client.Limits);
            await client.ConnectAsync();
            // A landed sonde below the horizon.
            await client.SetPositionAsync(new RotatorPosition(181, -2.5));
        }

        await serving.WaitAsync(TestTimeout);
        Assert.Equal(["P 181.00 0.00"], rotctld.Received);
    }

    [Fact]
    public async Task UnansweredCommandDropsTheSocketAndReconnectUsesAFreshOne()
    {
        using var rotctld = new FakeRotctld();
        // First connection never answers.
        var first = rotctld.ServeOneAsync(_ => null);

        await using var client = new HamlibRotatorClient(
            port: rotctld.Port, responseTimeout: TimeSpan.FromMilliseconds(300));
        await client.ConnectAsync();

        await Assert.ThrowsAsync<TimeoutException>(() => client.SetPositionAsync(new RotatorPosition(1, 1)));
        Assert.False(client.IsConnected);

        // The client closed the old socket rather than leaking it: the server sees end-of-stream.
        Assert.Equal(1, await first.WaitAsync(TestTimeout));

        // The short timeout was only to make the silent server time out. This server answers, but
        // a busy machine can take longer than 300 ms to deliver the reply, so wait as long as the
        // other tests do.
        client.ResponseTimeout = TestTimeout;

        var second = rotctld.ServeOneAsync(_ => "RPRT 0");
        await client.ConnectAsync();
        await client.SetPositionAsync(new RotatorPosition(2, 2));
        await client.DisposeAsync();

        Assert.Equal(1, await second.WaitAsync(TestTimeout));
        Assert.Equal(["P 1.00 1.00", "P 2.00 2.00"], rotctld.Received);
    }

    [Fact]
    public async Task ServerClosingTheConnectionAllowsAReconnect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var dropped = listener.AcceptTcpClientAsync();

        await using var client = new HamlibRotatorClient(port: port, responseTimeout: TestTimeout);
        await client.ConnectAsync();
        // Accept and immediately hang up, like a restarted rotctld.
        (await dropped).Dispose();

        await Assert.ThrowsAnyAsync<IOException>(() => client.SetPositionAsync(new RotatorPosition(1, 1)));
        Assert.False(client.IsConnected);

        var reaccepted = listener.AcceptTcpClientAsync();
        await client.ConnectAsync();
        using var server = await reaccepted.WaitAsync(TestTimeout);
        Assert.True(client.IsConnected);
    }

    [Fact]
    public void GeometryReturnsBearingAndElevation()
    {
        var position = RotatorGeometry.FromReceiverToSonde(
            receiverLatitude: 52,
            receiverLongitude: 13,
            receiverAltitudeMeters: 0,
            sondeLatitude: 52,
            sondeLongitude: 13.01,
            sondeAltitudeMeters: 1_000);

        Assert.Equal(90, position.AzimuthDegrees, 0);
        Assert.InRange(position.ElevationDegrees, 40, 90);
    }

    [Fact]
    public void EasycommClampsPositionToConfiguredLimits()
    {
        var limits = new RotatorLimits(10, 350, 5, 80);
        var command = EasycommProtocol.BuildPositionCommand(
            new RotatorPosition(2, 100), limits);

        Assert.Equal("AZ10.0 EL80.0\r\n", command);
    }
}
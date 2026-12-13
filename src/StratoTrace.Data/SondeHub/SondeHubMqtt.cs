using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;

namespace StratoTrace.Data.SondeHub;

/// <summary>
/// The few MQTT 3.1.1 packets a subscribe-only client sends, and a reader for the packets that
/// come back. SondeHub's live feed is MQTT over a websocket; this is all of MQTT StratoTrace needs.
/// </summary>
internal static class MqttPackets
{
    public const byte ConnAck = 2;
    public const byte Publish = 3;
    public const byte SubAck = 9;
    public const byte PingResp = 13;

    /// <summary>CONNECT with a clean session, no will and no login.</summary>
    public static byte[] Connect(string clientId, TimeSpan keepAlive)
    {
        var seconds = (ushort)Math.Clamp(keepAlive.TotalSeconds, 1, ushort.MaxValue);
        byte[] body = [.. Text("MQTT"), 4, 0x02, (byte)(seconds >> 8), (byte)seconds, .. Text(clientId)];
        return Packet(0x10, body);
    }

    /// <summary>SUBSCRIBE to each topic at QoS 0.</summary>
    public static byte[] Subscribe(ushort packetId, IEnumerable<string> topics)
    {
        var body = new List<byte> { (byte)(packetId >> 8), (byte)packetId };
        foreach (var topic in topics)
        {
            body.AddRange(Text(topic));
            body.Add(0);
        }

        return Packet(0x82, [.. body]);
    }

    public static byte[] PingRequest() => [0xC0, 0];

    public static byte[] Disconnect() => [0xE0, 0];

    /// <summary>A PUBLISH packet's topic and payload. QoS 1 and 2 carry a packet id, skipped here.</summary>
    public static (string Topic, ReadOnlyMemory<byte> Payload) ReadPublish(byte flags, ReadOnlyMemory<byte> body)
    {
        var span = body.Span;
        if (span.Length < 2)
        {
            throw new InvalidDataException("PUBLISH too short");
        }

        var topicLength = BinaryPrimitives.ReadUInt16BigEndian(span);
        var offset = 2 + topicLength + (((flags >> 1) & 3) > 0 ? 2 : 0);
        if (offset > span.Length)
        {
            throw new InvalidDataException("PUBLISH topic runs past the packet");
        }

        return (Encoding.UTF8.GetString(span.Slice(2, topicLength)), body[offset..]);
    }

    internal static byte[] Packet(byte header, byte[] body)
    {
        var length = new List<byte>();
        var remaining = body.Length;
        do
        {
            var digit = (byte)(remaining % 128);
            remaining /= 128;
            if (remaining > 0)
            {
                digit |= 0x80;
            }

            length.Add(digit);
        }
        while (remaining > 0);

        return [header, .. length, .. body];
    }

    private static byte[] Text(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return [(byte)(bytes.Length >> 8), (byte)bytes.Length, .. bytes];
    }
}

/// <summary>
/// Splits a byte stream into MQTT packets. A websocket message may hold part of a packet or
/// several packets, so bytes are buffered until each packet is whole.
/// </summary>
internal sealed class MqttPacketReader
{
    /// <summary>Larger packets are refused rather than buffered: nothing SondeHub sends comes close.</summary>
    public const int MaxPacketBytes = 4 * 1024 * 1024;

    private byte[] _buffer = new byte[4096];
    private int _count;

    public void Append(ReadOnlySpan<byte> data)
    {
        if (_count + data.Length > _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _count + data.Length));
        }

        data.CopyTo(_buffer.AsSpan(_count));
        _count += data.Length;
    }

    /// <summary>The next whole packet: its type (high nibble), flags (low nibble) and body.</summary>
    public bool TryRead(out byte type, out byte flags, out byte[] body)
    {
        type = 0;
        flags = 0;
        body = [];

        var length = 0;
        var multiplier = 1;
        var index = 1;
        while (true)
        {
            if (index >= _count)
            {
                return false;
            }

            if (index > 4)
            {
                throw new InvalidDataException("MQTT packet length is malformed");
            }

            var digit = _buffer[index++];
            length += (digit & 0x7F) * multiplier;
            multiplier *= 128;
            if ((digit & 0x80) == 0)
            {
                break;
            }
        }

        if (length > MaxPacketBytes)
        {
            throw new InvalidDataException($"MQTT packet of {length} bytes is too large");
        }

        if (_count < index + length)
        {
            return false;
        }

        type = (byte)(_buffer[0] >> 4);
        flags = (byte)(_buffer[0] & 0x0F);
        body = _buffer.AsSpan(index, length).ToArray();

        var used = index + length;
        _buffer.AsSpan(used, _count - used).CopyTo(_buffer);
        _count -= used;
        return true;
    }
}

/// <summary>
/// Runs one MQTT session over an open websocket: connects, subscribes, then hands each message to
/// the caller until the connection ends. It pings within the keepalive, and gives up on a
/// connection that has gone quiet for longer than that, so a dead link is noticed.
/// </summary>
internal static class MqttSubscriber
{
    public static async Task RunAsync(
        WebSocket socket,
        string clientId,
        IReadOnlyList<string> topics,
        Action<string, ReadOnlyMemory<byte>> onMessage,
        TimeSpan keepAlive,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = session.Token;
        using var sending = new SemaphoreSlim(1, 1);
        var lastHeardTicks = time.GetUtcNow().UtcTicks;

        await SendAsync(socket, sending, MqttPackets.Connect(clientId, keepAlive), token).ConfigureAwait(false);

        // Ping at half the keepalive; drop the link if nothing at all came back for 1.5 times it.
        var pinger = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(keepAlive / 2, time, token).ConfigureAwait(false);
                if (time.GetUtcNow().UtcTicks - Interlocked.Read(ref lastHeardTicks) > (keepAlive * 1.5).Ticks)
                {
                    await session.CancelAsync().ConfigureAwait(false);
                    return;
                }

                await SendAsync(socket, sending, MqttPackets.PingRequest(), token).ConfigureAwait(false);
            }
        }, token);

        var reader = new MqttPacketReader();
        var chunk = new byte[16 * 1024];
        var connected = false;
        try
        {
            while (true)
            {
                var received = await socket.ReceiveAsync(chunk, token).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    throw new WebSocketException(connected
                        ? "SondeHub closed the live feed"
                        : "SondeHub closed the live feed before it was set up");
                }

                Interlocked.Exchange(ref lastHeardTicks, time.GetUtcNow().UtcTicks);
                reader.Append(chunk.AsSpan(0, received.Count));
                while (reader.TryRead(out var type, out var flags, out var body))
                {
                    switch (type)
                    {
                        case MqttPackets.ConnAck:
                            if (body.Length < 2 || body[1] != 0)
                            {
                                throw new WebSocketException($"SondeHub refused the live feed (code {(body.Length > 1 ? body[1] : -1)})");
                            }

                            connected = true;
                            await SendAsync(socket, sending, MqttPackets.Subscribe(1, topics), token).ConfigureAwait(false);
                            break;

                        case MqttPackets.Publish:
                            var (topic, payload) = MqttPackets.ReadPublish(flags, body);
                            onMessage(topic, payload);
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("the SondeHub live feed went quiet");
        }
        finally
        {
            await session.CancelAsync().ConfigureAwait(false);
            try
            {
                await pinger.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
            {
            }

            if (socket.State == WebSocketState.Open)
            {
                using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await SendAsync(socket, sending, MqttPackets.Disconnect(), closing.Token).ConfigureAwait(false);
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, closing.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
                {
                }
            }
        }
    }

    /// <summary>A websocket takes one send at a time; the pings and the subscribe share it.</summary>
    private static async Task SendAsync(WebSocket socket, SemaphoreSlim sending, byte[] packet, CancellationToken cancellationToken)
    {
        await sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(packet, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            sending.Release();
        }
    }
}

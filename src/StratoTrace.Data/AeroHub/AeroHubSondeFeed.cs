using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using StratoTrace.Core;

namespace StratoTrace.Data.AeroHub;

/// <summary>
/// One decoded frame in AeroHub's radiosonde record format (the fields of its
/// <c>RadioSondeImportRecord</c>, the same shape as its NDJSON radiosonde import).
/// </summary>
public sealed record AeroHubSondeRecord(
    string Serial,
    string? SondeType,
    double Lat,
    double Lon,
    double AltitudeMeters,
    double AscentRateMetersPerSecond,
    double? TemperatureCelsius,
    double? HumidityPercent,
    double? PressureHpa,
    int FrameSequence,
    bool CrcValid,
    bool BurstKill,
    double? BatteryVoltage,
    double? FrequencyMHz,
    double? Rssi,
    string SourceApp,
    string SourceFormat,
    string SourceVersion,
    DateTimeOffset OriginalTimestampUtc,
    double? HorizontalSpeedMetersPerSecond = null,
    double? HeadingDegrees = null,
    int? Satellites = null);

/// <summary>
/// A small local HTTP feed of decoded sondes for AeroHub to pull. <c>GET /api/sondes</c> returns
/// the latest frame of every sonde heard recently; <c>GET /events</c> is a server-sent event
/// stream with one <c>sonde</c> event per frame decoded from then on. It is read-only, sends no
/// CORS headers (AeroHub's backend reads it, not a browser page), and listens on the loopback
/// address unless other computers are allowed.
/// </summary>
/// <remarks>
/// A raw <see cref="TcpListener"/> rather than HttpListener: HttpListener needs an administrator
/// to reserve any address other than localhost, and StratoTrace installs per user.
/// </remarks>
public sealed class AeroHubSondeFeed : IAsyncDisposable
{
    public const int DefaultPort = 5158;
    public const string SnapshotPath = "/api/sondes";
    public const string EventsPath = "/events";
    public const string SourceFormat = "application/x-ndjson; domain=radiosonde";

    /// <summary>Sondes not heard for this long are left out of the snapshot.</summary>
    public static readonly TimeSpan SnapshotWindow = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    private const int MaxClients = 16;
    private const int MaxRequestBytes = 8 * 1024;
    private const int MaxQueuedEventsPerClient = 500;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>A sonde this far below the highest point it reached, and falling, has burst.</summary>
    private const double BurstDropMeters = 300;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ILogger<AeroHubSondeFeed> _logger;
    private readonly string _softwareVersion;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, Latest> _latest = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Client> _clients = [];
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    private List<TcpListener> _listeners = [];
    private CancellationTokenSource? _running;
    private List<Task> _acceptLoops = [];
    private long _framesPublished;
    private bool _disposed;

    public AeroHubSondeFeed(ILogger<AeroHubSondeFeed> logger, string softwareVersion, TimeProvider? time = null)
    {
        _logger = logger;
        _softwareVersion = softwareVersion;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Raised when the feed starts, stops, fails, or a client comes or goes; on any thread.</summary>
    public event EventHandler? StatusChanged;

    public bool IsRunning { get; private set; }

    public int Port { get; private set; }

    public bool AllowsNetwork { get; private set; }

    /// <summary>Why the feed could not start, e.g. the port is in use; null when it is fine.</summary>
    public string? LastError { get; private set; }

    public int ClientCount
    {
        get
        {
            lock (_gate)
            {
                return _clients.Count;
            }
        }
    }

    public long FramesPublished => Interlocked.Read(ref _framesPublished);

    /// <summary>Starts, restarts or stops the feed to match the settings.</summary>
    public async Task ConfigureAsync(bool enabled, int port, bool allowNetwork)
    {
        await _lifecycle.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (enabled == IsRunning && (!enabled || (port == Port && allowNetwork == AllowsNetwork)))
            {
                return;
            }

            await StopCoreAsync();
            Port = port;
            AllowsNetwork = allowNetwork;
            LastError = null;
            if (enabled)
            {
                StartCore(port, allowNetwork);
            }
        }
        finally
        {
            _lifecycle.Release();
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Offers one decoded frame to AeroHub. Replayed frames and frames without a position are
    /// ignored: AeroHub keeps what it is sent as live tracks.
    /// </summary>
    public void Publish(SondeTelemetry frame, double channelFrequencyMhz)
    {
        if (frame.IsReplayed || !frame.HasValidPosition || string.IsNullOrWhiteSpace(frame.SerialNumber))
        {
            return;
        }

        string json;
        Client[] clients;
        lock (_gate)
        {
            var serial = frame.SerialNumber.Trim();
            _latest.TryGetValue(serial, out var previous);
            var highest = Math.Max(previous?.HighestAltitude ?? frame.AltitudeMeters, frame.AltitudeMeters);
            var burst = previous?.Record.BurstKill == true
                || (highest - frame.AltitudeMeters > BurstDropMeters && frame.VerticalVelocity < 0);
            var record = ToRecord(frame, channelFrequencyMhz, burst, _softwareVersion);
            _latest[serial] = new Latest(record, highest, _time.GetUtcNow());
            json = JsonSerializer.Serialize(record, Json);
            clients = [.. _clients];
        }

        Interlocked.Increment(ref _framesPublished);
        foreach (var client in clients)
        {
            client.Events.Writer.TryWrite(json);
        }
    }

    /// <summary>The latest frame of every sonde heard within <see cref="SnapshotWindow"/>.</summary>
    public IReadOnlyList<AeroHubSondeRecord> GetSnapshot()
    {
        var cutoff = _time.GetUtcNow() - SnapshotWindow;
        lock (_gate)
        {
            foreach (var stale in _latest.Where(pair => pair.Value.HeardAt < cutoff).Select(pair => pair.Key).ToArray())
            {
                _latest.Remove(stale);
            }

            return _latest.Values.Select(item => item.Record).OrderBy(record => record.Serial).ToArray();
        }
    }

    public static AeroHubSondeRecord ToRecord(SondeTelemetry frame, double channelFrequencyMhz, bool burst, string softwareVersion)
    {
        var frequency = frame.TransmitFrequencyMhz
            ?? (frame.FrequencyKhz is { } khz ? khz / 1000.0 : channelFrequencyMhz > 0 ? channelFrequencyMhz : null);
        return new AeroHubSondeRecord(
            frame.SerialNumber.Trim(),
            DescribeType(frame),
            frame.Latitude,
            frame.Longitude,
            frame.AltitudeMeters,
            frame.VerticalVelocity,
            frame.TemperatureCelsius,
            frame.RelativeHumidity,
            frame.PressureHpa,
            frame.FrameNumber,
            CrcValid: true,
            burst,
            frame.BatteryVolts,
            frequency is { } mhz ? Math.Round(mhz, 4) : null,
            Rssi: null,
            "StratoTrace",
            SourceFormat,
            softwareVersion,
            frame.Timestamp.ToUniversalTime(),
            frame.HorizontalVelocity,
            frame.Heading,
            frame.SatelliteCount > 0 ? frame.SatelliteCount : null);
    }

    /// <summary>The sub-model when the decoder reported one, otherwise the family name.</summary>
    public static string? DescribeType(SondeTelemetry frame)
    {
        if (!string.IsNullOrWhiteSpace(frame.Subtype))
        {
            return frame.Subtype.Trim();
        }

        return frame.Type switch
        {
            SondeType.Rs41 => "RS41",
            SondeType.Rs92 => "RS92",
            SondeType.Dfm09 => "DFM09",
            SondeType.Dfm17 => "DFM17",
            SondeType.M10 => "M10",
            SondeType.M20 => "M20",
            SondeType.Imet4 => "iMet-4",
            SondeType.Imet54 => "iMet-54",
            SondeType.MeiseiIms100 => "iMS-100",
            SondeType.MeiseiRs11g => "RS-11G",
            SondeType.Lms6 => "LMS6",
            SondeType.Mrz => "MRZ",
            SondeType.Windsond => "Windsond",
            _ => null,
        };
    }

    private void StartCore(int port, bool allowNetwork)
    {
        var listeners = new List<TcpListener>();
        try
        {
            if (allowNetwork)
            {
                var listener = new TcpListener(IPAddress.IPv6Any, port);
                listener.Server.DualMode = true;
                listener.Start();
                listeners.Add(listener);
            }
            else
            {
                // "localhost" can resolve to either loopback address, so listen on both.
                var v4 = new TcpListener(IPAddress.Loopback, port);
                v4.Start();
                listeners.Add(v4);
                if (Socket.OSSupportsIPv6)
                {
                    try
                    {
                        // Port 0 picks a free port; use the same one on both addresses.
                        var v6 = new TcpListener(IPAddress.IPv6Loopback, ((IPEndPoint)v4.LocalEndpoint).Port);
                        v6.Start();
                        listeners.Add(v6);
                    }
                    catch (SocketException ex)
                    {
                        _logger.LogDebug(ex, "AeroHub feed: IPv6 loopback not available");
                    }
                }
            }
        }
        catch (SocketException ex)
        {
            foreach (var listener in listeners)
            {
                listener.Stop();
            }

            LastError = ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? $"Port {port} is already in use by another program. Choose another port."
                : $"Could not listen on port {port}: {ex.Message}";
            _logger.LogWarning(ex, "AeroHub feed could not start on port {Port}", port);
            return;
        }

        var running = new CancellationTokenSource();
        _running = running;
        _listeners = listeners;
        _acceptLoops = listeners.Select(listener => Task.Run(() => AcceptLoopAsync(listener, running.Token))).ToList();
        Port = ((IPEndPoint)listeners[0].LocalEndpoint).Port;
        IsRunning = true;
        _logger.LogInformation("AeroHub feed listening on port {Port} ({Scope})", port, allowNetwork ? "network" : "this computer only");
    }

    private async Task StopCoreAsync()
    {
        if (_running is null)
        {
            IsRunning = false;
            return;
        }

        await _running.CancelAsync();
        foreach (var listener in _listeners)
        {
            listener.Stop();
        }

        Client[] clients;
        lock (_gate)
        {
            clients = [.. _clients];
        }

        foreach (var client in clients)
        {
            client.Events.Writer.TryComplete();
        }

        try
        {
            await Task.WhenAll(_acceptLoops).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or ObjectDisposedException or SocketException)
        {
        }

        _running.Dispose();
        _running = null;
        _listeners = [];
        _acceptLoops = [];
        IsRunning = false;
        _logger.LogInformation("AeroHub feed stopped");
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient connection;
            try
            {
                connection = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                break;
            }

            _ = Task.Run(() => ServeAsync(connection, cancellationToken), CancellationToken.None);
        }
    }

    private async Task ServeAsync(TcpClient connection, CancellationToken cancellationToken)
    {
        using var _ = connection;
        connection.NoDelay = true;
        try
        {
            var stream = connection.GetStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            var request = await ReadRequestAsync(stream, timeout.Token);
            if (request is null)
            {
                await WriteResponseAsync(stream, 400, "Bad Request", "text/plain", "Bad request.", head: false, cancellationToken);
                return;
            }

            var (method, path) = request.Value;
            var head = method == "HEAD";
            if (method is not ("GET" or "HEAD"))
            {
                await WriteResponseAsync(stream, 405, "Method Not Allowed", "text/plain", "Only GET is supported.", head: false, cancellationToken, "Allow: GET, HEAD\r\n");
                return;
            }

            switch (path)
            {
                case SnapshotPath:
                    await WriteResponseAsync(stream, 200, "OK", "application/json", JsonSerializer.Serialize(GetSnapshot(), Json), head, cancellationToken);
                    break;
                case EventsPath when !head:
                    await StreamEventsAsync(stream, cancellationToken);
                    break;
                case "/":
                    var info = new
                    {
                        app = "StratoTrace",
                        version = _softwareVersion,
                        snapshot = SnapshotPath,
                        events = EventsPath,
                        format = SourceFormat,
                    };
                    await WriteResponseAsync(stream, 200, "OK", "application/json", JsonSerializer.Serialize(info, Json), head, cancellationToken);
                    break;
                default:
                    await WriteResponseAsync(stream, 404, "Not Found", "text/plain", "Not found.", head, cancellationToken);
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The client went away or the feed is stopping.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AeroHub feed request failed");
        }
    }

    private async Task StreamEventsAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        Client? client = new Client(Channel.CreateBounded<string>(
            new BoundedChannelOptions(MaxQueuedEventsPerClient) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true }));
        lock (_gate)
        {
            if (_clients.Count >= MaxClients)
            {
                client = null;
            }
            else
            {
                _clients.Add(client);
            }
        }

        if (client is null)
        {
            await WriteResponseAsync(stream, 503, "Service Unavailable", "text/plain", "Too many clients.", head: false, cancellationToken);
            return;
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            const string headers = "HTTP/1.1 200 OK\r\n" +
                                   "Content-Type: text/event-stream; charset=utf-8\r\n" +
                                   "Cache-Control: no-cache\r\n" +
                                   "Connection: close\r\n" +
                                   "X-Content-Type-Options: nosniff\r\n\r\n" +
                                   "retry: 2000\n\n";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(headers), cancellationToken);
            await stream.FlushAsync(cancellationToken);

            var reader = client.Events.Reader;
            while (!cancellationToken.IsCancellationRequested)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wait.CancelAfter(KeepAliveInterval);
                string text;
                try
                {
                    if (!await reader.WaitToReadAsync(wait.Token))
                    {
                        break;
                    }

                    var batch = new StringBuilder();
                    while (reader.TryRead(out var json))
                    {
                        batch.Append("event: sonde\ndata: ").Append(json).Append("\n\n");
                    }

                    text = batch.ToString();
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    text = ": ping\n\n";
                }

                await stream.WriteAsync(Encoding.UTF8.GetBytes(text), cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
        }
        finally
        {
            lock (_gate)
            {
                _clients.Remove(client);
            }

            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Reads the request line and headers; returns the method and path, or null if malformed.</summary>
    private static async Task<(string Method, string Path)?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestBytes];
        var length = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0)
            {
                return null;
            }

            length += read;
            var text = Encoding.ASCII.GetString(buffer, 0, length);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0)
            {
                var requestLine = text[..text.IndexOf("\r\n", StringComparison.Ordinal)];
                var parts = requestLine.Split(' ');
                if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
                {
                    return null;
                }

                var target = parts[1];
                var query = target.IndexOf('?');
                var path = query >= 0 ? target[..query] : target;
                return (parts[0], path.Length > 1 ? path.TrimEnd('/') : path);
            }

            if (length == buffer.Length)
            {
                return null;
            }
        }
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int status,
        string reason,
        string contentType,
        string body,
        bool head,
        CancellationToken cancellationToken,
        string extraHeaders = "")
    {
        var content = Encoding.UTF8.GetBytes(body);
        var headers = $"HTTP/1.1 {status} {reason}\r\n" +
                      $"Content-Type: {contentType}; charset=utf-8\r\n" +
                      $"Content-Length: {content.Length}\r\n" +
                      "Cache-Control: no-store\r\n" +
                      "Connection: close\r\n" +
                      "X-Content-Type-Options: nosniff\r\n" +
                      extraHeaders + "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), cancellationToken);
        if (!head)
        {
            await stream.WriteAsync(content, cancellationToken);
        }

        await stream.FlushAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await StopCoreAsync();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private sealed record Latest(AeroHubSondeRecord Record, double HighestAltitude, DateTimeOffset HeardAt);

    private sealed record Client(Channel<string> Events);
}

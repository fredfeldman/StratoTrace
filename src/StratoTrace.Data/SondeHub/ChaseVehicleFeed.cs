using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace StratoTrace.Data.SondeHub;

/// <summary>
/// News of chase vehicles: a set of reports, or a problem getting them. Vehicles is null when it
/// is a problem.
/// </summary>
public sealed record ChaseVehicleFetch(DateTimeOffset At, IReadOnlyList<ChaseVehicle>? Vehicles, string? Error)
{
    public bool Succeeded => Vehicles is not null;
}

/// <summary>
/// Follows SondeHub's chase cars while turned on. It only reads: it never sends anything to
/// SondeHub. SondeHub asks clients not to poll its API, so this asks once for the last half hour,
/// then follows the live feed (MQTT over a websocket) of station reports, in which chase cars mark
/// themselves mobile. SondeHub cannot filter by area; <see cref="ChaseVehicleTracker"/> picks the
/// nearby cars.
/// </summary>
public sealed class ChaseVehicleFeed : IAsyncDisposable
{
    /// <summary>
    /// Listener reports from the last 30 minutes, asked for once when turned on. Older ones would
    /// be dropped anyway, and a longer duration makes the answer much bigger.
    /// </summary>
    public static readonly Uri Endpoint = new("https://api.v2.sondehub.org/listeners/telemetry?duration=30m");

    /// <summary>Gives the address of the live feed, fetched afresh before each connection.</summary>
    public static readonly Uri WebSocketEndpoint = new("https://api.v2.sondehub.org/sondes/websocket");

    /// <summary>The live feed's topic for batches of station reports.</summary>
    public const string ListenerTopic = "batch-listener";

    /// <summary>Wait after the live feed drops, doubling on each failure up to <see cref="MaxReconnectDelay"/>.</summary>
    public static readonly TimeSpan FirstReconnectDelay = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromMinutes(5);

    /// <summary>A connection that lasted this long was healthy: the next drop waits the shortest time again.</summary>
    private static readonly TimeSpan HealthyConnection = TimeSpan.FromMinutes(2);

    private readonly HttpClient _http;
    private readonly ILogger<ChaseVehicleFeed> _logger;
    private readonly string _userAgent;
    private readonly TimeProvider _time;
    private readonly Uri _endpoint;
    private readonly Uri _webSocketEndpoint;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;
    private readonly object _gate = new();

    private CancellationTokenSource? _running;
    private Task _loop = Task.CompletedTask;

    public ChaseVehicleFeed(
        HttpClient http,
        ILogger<ChaseVehicleFeed> logger,
        string userAgent,
        TimeProvider? time = null,
        Uri? endpoint = null,
        Uri? webSocketEndpoint = null,
        Func<Uri, CancellationToken, Task<WebSocket>>? connect = null)
    {
        _http = http;
        _logger = logger;
        _userAgent = userAgent;
        _time = time ?? TimeProvider.System;
        _endpoint = endpoint ?? Endpoint;
        _webSocketEndpoint = webSocketEndpoint ?? WebSocketEndpoint;
        _connect = connect ?? ConnectAsync;
    }

    /// <summary>Raised for each set of reports, and for each problem, on a background thread.</summary>
    public event EventHandler<ChaseVehicleFetch>? Fetched;

    /// <summary>MQTT keepalive: pings go at half this, and a link silent for longer is dropped.</summary>
    internal TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The first wait after the live feed drops; shorter in tests.</summary>
    internal TimeSpan ReconnectDelay { get; init; } = FirstReconnectDelay;

    public bool IsEnabled
    {
        get
        {
            lock (_gate)
            {
                return _running is not null;
            }
        }
    }

    /// <summary>Starts following the chase cars, or stops.</summary>
    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (enabled)
            {
                if (_running is not null)
                {
                    return;
                }

                _running = new CancellationTokenSource();
                var token = _running.Token;
                _loop = Task.Run(() => RunAsync(token));
            }
            else if (_running is not null)
            {
                _running.Cancel();
                _running.Dispose();
                _running = null;
            }
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Once, for the cars that reported in the last half hour; the live feed has the rest.
            Raise(await FetchAsync(cancellationToken).ConfigureAwait(false), cancellationToken);

            var delay = ReconnectDelay;
            while (!cancellationToken.IsCancellationRequested)
            {
                var started = _time.GetUtcNow();
                string problem;
                try
                {
                    await FollowLiveFeedAsync(cancellationToken).ConfigureAwait(false);
                    problem = "the SondeHub live feed ended";
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is WebSocketException or HttpRequestException or TimeoutException
                                               or InvalidDataException or IOException or OperationCanceledException)
                {
                    problem = ex switch
                    {
                        HttpRequestException => "can't reach SondeHub",
                        OperationCanceledException => "SondeHub didn't answer in time",
                        _ => ex.Message,
                    };
                }

                if (_time.GetUtcNow() - started >= HealthyConnection)
                {
                    delay = ReconnectDelay;
                }

                _logger.LogInformation("Chase vehicles: {Problem}; reconnecting in {Delay}", problem, delay);
                Raise(new ChaseVehicleFetch(_time.GetUtcNow(), null, $"{problem}. Trying again in {Describe(delay)}"), cancellationToken);

                await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxReconnectDelay.Ticks));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // Showing chase cars is a nicety; it must never take the app down.
            _logger.LogError(ex, "Chase vehicle feed failed");
            Raise(new ChaseVehicleFetch(_time.GetUtcNow(), null, "the SondeHub live feed failed"), cancellationToken);
        }
    }

    private async Task FollowLiveFeedAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _webSocketEndpoint);
        request.Headers.UserAgent.TryParseAdd(_userAgent);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new WebSocketException($"SondeHub answered {(int)response.StatusCode}");
        }

        var address = (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme is not ("wss" or "ws"))
        {
            throw new WebSocketException("SondeHub gave no live feed address");
        }

        using var socket = await _connect(url, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Chase vehicles: following the SondeHub live feed");

        // SondeHub asks for a client id that is unique and names the app.
        var clientId = $"StratoTrace-{Guid.NewGuid():N}"[..24];
        await MqttSubscriber.RunAsync(socket, clientId, [ListenerTopic], OnMessage, KeepAlive, _time, cancellationToken)
            .ConfigureAwait(false);

        void OnMessage(string topic, ReadOnlyMemory<byte> payload)
        {
            if (topic != ListenerTopic)
            {
                return;
            }

            var vehicles = ChaseVehicleParser.ParseBatch(Encoding.UTF8.GetString(payload.Span), _time.GetUtcNow());
            if (vehicles.Count > 0)
            {
                Raise(new ChaseVehicleFetch(_time.GetUtcNow(), vehicles, null), cancellationToken);
            }
        }
    }

    private async Task<WebSocket> ConnectAsync(Uri url, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.AddSubProtocol("mqtt");
            socket.Options.SetRequestHeader("User-Agent", _userAgent);

            // SondeHub pays for the data it sends, and asks clients to accept compression.
            socket.Options.DangerousDeflateOptions = new WebSocketDeflateOptions();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await socket.ConnectAsync(url, timeout.Token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>One request for the last half hour. Failures are reported in the result, not thrown.</summary>
    public async Task<ChaseVehicleFetch> FetchAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _endpoint);
        request.Headers.UserAgent.TryParseAdd(_userAgent);

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Fail($"SondeHub answered {(int)response.StatusCode}");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var vehicles = ChaseVehicleParser.Parse(json);
            _logger.LogDebug("SondeHub lists {Count} chase vehicle(s)", vehicles.Count);
            return new ChaseVehicleFetch(_time.GetUtcNow(), vehicles, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                   && !cancellationToken.IsCancellationRequested)
        {
            return Fail(ex is TaskCanceledException ? "SondeHub didn't answer in time" : "Can't reach SondeHub");
        }
    }

    private ChaseVehicleFetch Fail(string error)
    {
        _logger.LogInformation("Chase vehicles: {Error}", error);
        return new ChaseVehicleFetch(_time.GetUtcNow(), null, error);
    }

    private void Raise(ChaseVehicleFetch fetch, CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
        {
            Fetched?.Invoke(this, fetch);
        }
    }

    private static string Describe(TimeSpan delay) =>
        delay >= TimeSpan.FromMinutes(1) ? $"{delay.TotalMinutes:F0} min" : $"{delay.TotalSeconds:F0} s";

    public async ValueTask DisposeAsync()
    {
        Task loop;
        lock (_gate)
        {
            _running?.Cancel();
            _running?.Dispose();
            _running = null;
            loop = _loop;
        }

        try
        {
            await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }
}

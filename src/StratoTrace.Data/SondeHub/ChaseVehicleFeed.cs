using Microsoft.Extensions.Logging;

namespace StratoTrace.Data.SondeHub;

/// <summary>The outcome of one request for chase vehicles. Vehicles is null when it failed.</summary>
public sealed record ChaseVehicleFetch(DateTimeOffset At, IReadOnlyList<ChaseVehicle>? Vehicles, string? Error)
{
    public bool Succeeded => Vehicles is not null;
}

/// <summary>
/// Asks SondeHub, while turned on, where the chase cars are. It only reads: it never sends
/// anything to SondeHub. SondeHub cannot search by area, so every mobile uploader heard in the
/// last half hour is fetched and <see cref="ChaseVehicleTracker"/> picks the nearby ones.
/// </summary>
public sealed class ChaseVehicleFeed : IAsyncDisposable
{
    /// <summary>
    /// Listener reports from the last 30 minutes. Older ones would be dropped anyway, and a longer
    /// duration makes the answer much bigger.
    /// </summary>
    public static readonly Uri Endpoint = new("https://api.v2.sondehub.org/listeners/telemetry?duration=30m");

    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly ILogger<ChaseVehicleFeed> _logger;
    private readonly string _userAgent;
    private readonly TimeProvider _time;
    private readonly Uri _endpoint;
    private readonly object _gate = new();

    private CancellationTokenSource? _running;
    private Task _loop = Task.CompletedTask;

    public ChaseVehicleFeed(
        HttpClient http,
        ILogger<ChaseVehicleFeed> logger,
        string userAgent,
        TimeProvider? time = null,
        Uri? endpoint = null)
    {
        _http = http;
        _logger = logger;
        _userAgent = userAgent;
        _time = time ?? TimeProvider.System;
        _endpoint = endpoint ?? Endpoint;
    }

    /// <summary>Raised after each request, on a background thread.</summary>
    public event EventHandler<ChaseVehicleFetch>? Fetched;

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

    /// <summary>Starts asking straight away, then every <see cref="PollInterval"/>; or stops.</summary>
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
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var result = await FetchAsync(cancellationToken).ConfigureAwait(false);
                if (!cancellationToken.IsCancellationRequested)
                {
                    Fetched?.Invoke(this, result);
                }

                await Task.Delay(PollInterval, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Showing chase cars is a nicety; it must never take the app down.
                _logger.LogError(ex, "Chase vehicle loop failed");
                try
                {
                    await Task.Delay(PollInterval, _time, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>One request. Failures are reported in the result, not thrown.</summary>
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

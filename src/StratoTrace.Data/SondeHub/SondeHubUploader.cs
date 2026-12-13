using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using StratoTrace.Core;

namespace StratoTrace.Data.SondeHub;

/// <summary>Outcome of the most recent upload, for the settings page.</summary>
public sealed record SondeHubUploadStatus(DateTimeOffset At, bool Succeeded, string Message);

/// <summary>
/// Queues decoded frames and uploads them to SondeHub in gzip-compressed batches, the way
/// SondeHub asks uploaders to behave: a batch every 15 s (30 s while DFMs are heard, so SondeHub's
/// altitude check has enough points), retries only on server errors, and the station position at
/// most every few hours. Every payload sent is also appended to a JSON-lines log, which is the
/// sample data SondeHub asks for before it allows a new uploader.
/// </summary>
public sealed class SondeHubUploader : IAsyncDisposable
{
    public static readonly Uri TelemetryEndpoint = new("https://api.v2.sondehub.org/sondes/telemetry");
    public static readonly Uri ListenerEndpoint = new("https://api.v2.sondehub.org/listeners");

    public static readonly TimeSpan UploadInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DfmUploadInterval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ListenerInterval = TimeSpan.FromHours(6);

    private const int MaxRetries = 5;

    /// <summary>Upper bound on queued frames, so a long outage cannot grow memory without limit.</summary>
    private const int MaxQueuedFrames = 5_000;

    private readonly HttpClient _http;
    private readonly ILogger<SondeHubUploader> _logger;
    private readonly string? _payloadLogDirectory;
    private readonly TimeProvider _time;
    private readonly Channel<JsonObject> _queue = Channel.CreateBounded<JsonObject>(
        new BoundedChannelOptions(MaxQueuedFrames) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _loop;
    private readonly object _gate = new();

    private SondeHubStation? _station;
    private bool _enabled;
    private bool _shareStation;
    private DateTimeOffset _lastListenerUpload = DateTimeOffset.MinValue;
    private bool _listenerDirty = true;
    private bool _dfmHeard;

    public SondeHubUploader(
        HttpClient http,
        ILogger<SondeHubUploader> logger,
        string? payloadLogDirectory = null,
        TimeProvider? time = null,
        bool startLoop = true,
        bool sendToSondeHub = true)
    {
        _http = http;
        _logger = logger;
        _payloadLogDirectory = payloadLogDirectory;
        _time = time ?? TimeProvider.System;
        _send = sendToSondeHub;
        _loop = startLoop ? Task.Run(() => RunAsync(_stopping.Token)) : Task.CompletedTask;
    }

    /// <summary>Raised after each upload attempt, on a background thread.</summary>
    public event EventHandler<SondeHubUploadStatus>? StatusChanged;

    /// <summary>
    /// Raised, at most every few seconds, when frames are held back, on the decoding thread. With
    /// every frame held back no upload is attempted, so <see cref="StatusChanged"/> never fires.
    /// </summary>
    public event EventHandler? CountsChanged;

    private static readonly TimeSpan CountsChangedInterval = TimeSpan.FromSeconds(5);
    private DateTimeOffset _lastCountsChanged = DateTimeOffset.MinValue;
    private volatile string? _lastHeldBackReason;

    /// <summary>Why the most recent frame was held back, or null if none has been.</summary>
    public string? LastHeldBackReason => _lastHeldBackReason;

    private long _framesUploaded;
    private long _framesRejected;
    private long _framesLogged;
    private readonly bool _send;

    /// <summary>
    /// Frames written to the payload log but not sent, because sending is switched off until
    /// SondeHub has validated StratoTrace. The log is the sample data SondeHub asks for.
    /// </summary>
    public long FramesLogged => Interlocked.Read(ref _framesLogged);

    /// <summary>Whether anything is sent to SondeHub, or frames are only logged.</summary>
    public bool SendsToSondeHub => _send;

    public long FramesUploaded => Interlocked.Read(ref _framesUploaded);

    /// <summary>Frames held back because SondeHub would not accept them (no fix, encrypted, replayed, ...).</summary>
    public long FramesRejected => Interlocked.Read(ref _framesRejected);

    public SondeHubUploadStatus? LastStatus { get; private set; }

    public bool IsEnabled
    {
        get
        {
            lock (_gate)
            {
                return _enabled && _station is not null;
            }
        }
    }

    /// <summary>
    /// Applies the user's settings. Uploading needs a callsign; without one nothing is sent.
    /// </summary>
    public void Configure(bool enabled, bool shareStation, SondeHubStation station)
    {
        ArgumentNullException.ThrowIfNull(station);

        lock (_gate)
        {
            var valid = !string.IsNullOrWhiteSpace(station.Callsign);
            _listenerDirty |= _station != station || _shareStation != shareStation;
            _enabled = enabled && valid;
            _shareStation = shareStation;
            _station = valid ? station : null;
        }
    }

    /// <summary>
    /// Queues a frame for the next batch. Frames are formatted now, with the station settings in
    /// force when they were heard.
    /// </summary>
    public void Enqueue(SondeTelemetry frame, double? receiveFrequencyMhz)
    {
        SondeHubStation? station;
        lock (_gate)
        {
            station = _enabled ? _station : null;
        }

        // A replayed recording is past data; it must never reach the live map.
        if (station is null || frame.IsReplayed)
        {
            return;
        }

        var payload = SondeHubTelemetryFormatter.Format(frame, station, receiveFrequencyMhz, out var rejection);
        if (payload is null)
        {
            Interlocked.Increment(ref _framesRejected);
            _logger.LogDebug("Not uploading {Serial} frame {Frame} to SondeHub: {Reason}",
                frame.SerialNumber, frame.FrameNumber, rejection);

            var changed = _lastHeldBackReason != rejection;
            _lastHeldBackReason = rejection;
            var now = _time.GetUtcNow();
            bool notify;
            lock (_gate)
            {
                notify = changed || now - _lastCountsChanged >= CountsChangedInterval;
                if (notify)
                {
                    _lastCountsChanged = now;
                }
            }

            if (changed)
            {
                _logger.LogInformation("Holding back {Serial} frames from SondeHub: {Reason}", frame.SerialNumber, rejection);
            }

            if (notify)
            {
                CountsChanged?.Invoke(this, EventArgs.Empty);
            }

            return;
        }

        if (frame.Type is SondeType.Dfm09 or SondeType.Dfm17)
        {
            _dfmHeard = true;
        }

        _queue.Writer.TryWrite(payload);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_dfmHeard ? DfmUploadInterval : UploadInterval, _time, cancellationToken)
                    .ConfigureAwait(false);
                await FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // The uploader must never take the app down; log and try again next interval.
                _logger.LogError(ex, "SondeHub upload loop failed");
            }
        }
    }

    /// <summary>Uploads everything queued, then the station position if it is due.</summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        var batch = new JsonArray();
        while (_queue.Reader.TryRead(out var payload))
        {
            batch.Add(payload);
        }

        if (batch.Count > 0)
        {
            await UploadTelemetryAsync(batch, cancellationToken).ConfigureAwait(false);
        }

        SondeHubStation? station;
        bool due;
        lock (_gate)
        {
            station = _enabled ? _station : null;
            due = station is not null
                  && (_listenerDirty || _time.GetUtcNow() - _lastListenerUpload >= ListenerInterval);
        }

        // Test mode promises nothing is published. Listener uploads have no test flag, so the
        // station is only listed once test mode is off.
        if (due && station is not null && !station.TestMode && _send)
        {
            await UploadListenerAsync(station, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task UploadTelemetryAsync(JsonArray batch, CancellationToken cancellationToken)
    {
        var json = batch.ToJsonString();
        await AppendPayloadLogAsync(batch, cancellationToken).ConfigureAwait(false);

        if (!_send)
        {
            Interlocked.Add(ref _framesLogged, batch.Count);
            Report(true, $"Logged {batch.Count} frame(s) for validation; nothing sent");
            return;
        }

        var compressed = Gzip(json);
        var count = batch.Count;

        for (var attempt = 1; attempt <= MaxRetries; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, TelemetryEndpoint)
            {
                Content = new ByteArrayContent(compressed),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Content.Headers.ContentEncoding.Add("gzip");
            AddCommonHeaders(request);

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                       && !cancellationToken.IsCancellationRequested)
            {
                // A network failure drops this batch, as SondeHub's own uploaders do: the frames
                // are stale by the next interval.
                Report(false, $"Upload of {count} frame(s) failed: {ex.Message}");
                return;
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var code = (int)response.StatusCode;

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    Interlocked.Add(ref _framesUploaded, count);
                    Report(true, $"Uploaded {count} frame(s)");
                    return;
                }

                if (code is >= 201 and < 300)
                {
                    // Some or all frames were refused; the body lists an error per refused frame.
                    // SondeHub answers this way when it refuses the software outright, so count
                    // only what it kept.
                    var refused = Math.Min(CountErrors(body), count);
                    var kept = count - refused;
                    Interlocked.Add(ref _framesUploaded, kept);
                    Report(kept > 0, kept == count
                        ? $"Uploaded {count} frame(s) with warnings: {Summarise(body)}"
                        : $"SondeHub refused {refused} of {count} frame(s): {Summarise(body)}");
                    return;
                }

                if (code >= 500 && attempt < MaxRetries)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt), _time, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // 4xx (and 5xx after retrying) will not succeed on a resend.
                Report(false, $"SondeHub refused {count} frame(s): {code} {Summarise(body)}");
                return;
            }
        }
    }

    private async Task UploadListenerAsync(SondeHubStation station, CancellationToken cancellationToken)
    {
        bool share;
        lock (_gate)
        {
            share = _shareStation;
        }

        // Not sharing still registers the callsign, just with no position, so it stays off the map.
        var body = SondeHubTelemetryFormatter.FormatListener(share ? station : station with { Position = null });

        using var request = new HttpRequestMessage(HttpMethod.Put, ListenerEndpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        AddCommonHeaders(request);

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                lock (_gate)
                {
                    _lastListenerUpload = _time.GetUtcNow();
                    _listenerDirty = false;
                }

                Report(true, share && station.Position is not null
                    ? "Station listed on the SondeHub map"
                    : "Station details sent (no position)");
            }
            else
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                Report(false, $"SondeHub refused the station details: {(int)response.StatusCode} {Summarise(text)}");

                // Do not retry a refusal every 15 s; wait for the normal interval or a settings change.
                lock (_gate)
                {
                    _lastListenerUpload = _time.GetUtcNow();
                    _listenerDirty = false;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                   && !cancellationToken.IsCancellationRequested)
        {
            Report(false, $"Could not send the station details: {ex.Message}");
        }
    }

    private void AddCommonHeaders(HttpRequestMessage request)
    {
        SondeHubStation? station;
        lock (_gate)
        {
            station = _station;
        }

        if (station is not null)
        {
            request.Headers.UserAgent.TryParseAdd($"{station.SoftwareName}/{station.SoftwareVersion}");
        }

        // SondeHub corrects for the uploader's clock offset using this.
        request.Headers.Date = _time.GetUtcNow();
    }

    private void Report(bool succeeded, string message)
    {
        var status = new SondeHubUploadStatus(_time.GetUtcNow(), succeeded, message);
        LastStatus = status;

        if (succeeded)
        {
            _logger.LogInformation("SondeHub: {Message}", message);
        }
        else
        {
            _logger.LogWarning("SondeHub: {Message}", message);
        }

        StatusChanged?.Invoke(this, status);
    }

    /// <summary>How many entries a SondeHub response's "errors" list holds; 0 if it has none.</summary>
    internal static int CountErrors(string body)
    {
        try
        {
            return JsonNode.Parse(body) is JsonObject { } root && root["errors"] is JsonArray errors ? errors.Count : 0;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>Pulls the error messages out of a SondeHub response, or trims the raw text.</summary>
    internal static string Summarise(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "(no details)";
        }

        try
        {
            if (JsonNode.Parse(body) is JsonObject root)
            {
                var messages = new List<string>();
                if (root["errors"] is JsonArray errors)
                {
                    messages.AddRange(errors
                        .Select(error => error?["error_message"]?.GetValue<string>())
                        .OfType<string>());
                }

                if (root["warnings"] is JsonArray warnings)
                {
                    messages.AddRange(warnings
                        .Select(warning => warning?["warning_message"]?.GetValue<string>())
                        .OfType<string>());
                }

                if (messages.Count > 0)
                {
                    return string.Join("; ", messages.Distinct().Take(5));
                }

                if (root["message"]?.GetValue<string>() is { } message)
                {
                    return message;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }

        var trimmed = body.Trim();
        return trimmed.Length <= 300 ? trimmed : trimmed[..300] + "...";
    }

    private async Task AppendPayloadLogAsync(JsonArray batch, CancellationToken cancellationToken)
    {
        if (_payloadLogDirectory is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_payloadLogDirectory);
            var path = Path.Combine(
                _payloadLogDirectory,
                $"sondehub-{_time.GetUtcNow():yyyyMMdd}.jsonl");

            var lines = new StringBuilder();
            foreach (var payload in batch)
            {
                lines.AppendLine(payload!.ToJsonString());
            }

            await File.AppendAllTextAsync(path, lines.ToString(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not write the SondeHub payload log");
        }
    }

    private static byte[] Gzip(string json)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(json));
        }

        return output.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        // Send what is left, briefly, so frames heard just before closing are not lost.
        if (IsEnabled)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _stopping.Dispose();
    }
}

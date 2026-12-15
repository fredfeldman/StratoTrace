using System.Threading.Channels;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using StratoTrace.Core;
using StratoTrace.Decoders;
using StratoTrace.Sdr;

namespace StratoTrace.App.Services;

/// <summary>
/// One sonde being decoded: its own extractor, decoder process and telemetry collector, fed
/// from the shared IQ stream. Several of these run side by side, one per sonde in the window.
/// </summary>
public sealed partial class DecodeChannel : ObservableObject, IAsyncDisposable
{
    private readonly RadioSession _session;
    private readonly ILogger _logger;
    private readonly Func<SondeTelemetry, DecodeChannel, CancellationToken, Task> _onTelemetry;

    private SondePipeline? _pipeline;
    private ChannelReader<IqBlock>? _feed;
    private CancellationTokenSource? _cts;
    private Task? _collectTask;
    private int _disposed;

    public DecodeChannel(
        SondeType sondeType,
        double frequencyMhz,
        string decoderPath,
        RadioSession session,
        Func<SondeTelemetry, DecodeChannel, CancellationToken, Task> onTelemetry,
        ILogger logger)
    {
        SondeType = sondeType;
        FrequencyMhz = frequencyMhz;
        DecoderPath = decoderPath;
        _session = session;
        _onTelemetry = onTelemetry;
        _logger = logger;
    }

    public SondeType SondeType { get; }

    public double FrequencyMhz { get; }

    /// <summary>Why this channel may not decode, found when it started (e.g. on the centre spike).</summary>
    public string? Warning { get; init; }

    public string DecoderPath { get; }

    public DateTimeOffset StartedAt { get; private set; }

    /// <summary>When the last frame was decoded, or null before the first one.</summary>
    public DateTimeOffset? LastFrameAt => FrameCount > 0 ? _lastFrameAt : null;

    [ObservableProperty]
    private string _serialNumber = "-";

    [ObservableProperty]
    private int _frameCount;

    [ObservableProperty]
    private int _restartCount;

    [ObservableProperty]
    private SondeTelemetry? _latest;

    [ObservableProperty]
    private string _status = "Starting";

    [ObservableProperty]
    private bool _isRunning;

    /// <summary>Frames per minute, the clearest single indicator of link quality.</summary>
    [ObservableProperty]
    private string _frameRate = "-";

    /// <summary>How long ago the last frame arrived, the fastest feedback while adjusting the gain.</summary>
    [ObservableProperty]
    private string _lastFrame = "-";

    /// <summary>The sonde's signal above the noise floor, set by the Radio tab from its spectrum.</summary>
    [ObservableProperty]
    private string _signal = "-";

    /// <summary>
    /// Share of the radio's samples this channel lost over the last minute because it fell
    /// behind, usually because the PC is too busy. Lost samples mean missed frames.
    /// </summary>
    [ObservableProperty]
    private string _lost = "-";

    public string Label => $"{SondeType} @ {FrequencyMhz:F4} MHz";

    public event EventHandler<string>? Diagnostic;

    public async Task StartAsync()
    {
        StartedAt = DateTimeOffset.UtcNow;

        _pipeline = new SondePipeline(
            new SondePipelineOptions
            {
                SondeType = SondeType,
                DecoderPath = DecoderPath,
                SondeFrequencyHz = FrequencyMhz * 1e6,
            },
            _logger);

        _pipeline.DecoderDiagnostic += OnDecoderDiagnostic;

        _feed = _session.Subscribe(capacity: 32);
        _cts = new CancellationTokenSource();

        var token = _cts.Token;
        await _pipeline.StartAsync(_feed, token);

        var pipeline = _pipeline;
        _collectTask = Task.Run(() => CollectAsync(pipeline, token), token);

        IsRunning = true;
        Status = Warning is null ? "Waiting for frames" : "Waiting for frames (on the radio's centre spike)";
    }

    /// <summary>Refreshed on a timer by the owner so all channels update together.</summary>
    public void RefreshStatistics()
    {
        if (_pipeline is null)
        {
            return;
        }

        RestartCount = _pipeline.RestartCount;
        UpdateLoss();

        // A decoder that crashed too often is not restarted; say so instead of "Decoding".
        if (IsRunning && _pipeline.Failure is { } failure)
        {
            IsRunning = false;
            Status = $"Stopped: {failure}";
            FrameRate = "-";
            Diagnostic?.Invoke(this, $"[{FrequencyMhz:F3}] Stopped: {failure}. Stop this decoder and add it again to retry.");
            return;
        }

        if (!IsRunning)
        {
            LastFrame = "-";
            return;
        }

        if (FrameCount > 0)
        {
            var age = DateTimeOffset.UtcNow - _lastFrameAt;
            LastFrame = age.TotalSeconds < 60 ? $"{(int)age.TotalSeconds} s ago" : $"{(int)age.TotalMinutes} min ago";
        }

        // Over the last minute, not since the start: a sonde that has just gone out of range
        // should show it now, not after an hour of averaging.
        var now = DateTimeOffset.UtcNow;
        while (_recentFrames.Count > 0 && now - _recentFrames.Peek() > RateWindow)
        {
            _recentFrames.Dequeue();
        }

        var window = now - StartedAt < RateWindow ? now - StartedAt : RateWindow;
        FrameRate = window.TotalSeconds >= 10 && FrameCount > 0
            ? $"{_recentFrames.Count / window.TotalMinutes:F1} /min"
            : "-";

        if (_pipeline.IsOutsideWindow)
        {
            Status = "Waiting: outside the radio's tuned window";
        }
        else if (FrameCount > 0 && now - _lastFrameAt > SilentAfter)
        {
            Status = $"No frames for {(int)(now - _lastFrameAt).TotalMinutes} min {(now - _lastFrameAt).Seconds:D2} s";
        }
        else if (Status.StartsWith("Waiting: outside", StringComparison.Ordinal))
        {
            Status = FrameCount > 0 ? "Decoding" : "Waiting for frames";
        }
    }

    private readonly Queue<(DateTimeOffset At, IqSubscriberStatistics Statistics)> _lossSamples = new();
    private bool _lossReported;

    private void UpdateLoss()
    {
        if (_feed is not { } feed)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var current = _session.Statistics(feed);
        _lossSamples.Enqueue((now, current));
        while (_lossSamples.Count > 1 && now - _lossSamples.Peek().At > RateWindow)
        {
            _lossSamples.Dequeue();
        }

        var (_, oldest) = _lossSamples.Peek();
        var offered = current.Offered - oldest.Offered;
        var dropped = current.Dropped - oldest.Dropped;
        if (offered <= 0 || dropped <= 0)
        {
            Lost = "-";
            return;
        }

        var share = 100.0 * dropped / offered;
        Lost = $"{share:F1} %";

        if (!_lossReported && share >= 1)
        {
            _lossReported = true;
            Diagnostic?.Invoke(this,
                $"[{FrequencyMhz:F3}] Losing {share:F1} % of the radio's samples: the PC can't keep up. " +
                "Frames will be missed; try fewer decoders or a lower sample rate.");
        }
    }

    private static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SilentAfter = TimeSpan.FromSeconds(30);
    private readonly Queue<DateTimeOffset> _recentFrames = new();
    private DateTimeOffset _lastFrameAt;

    private async Task CollectAsync(SondePipeline pipeline, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var frame in pipeline.Telemetry.ReadAllAsync(cancellationToken))
            {
                await _onTelemetry(frame, this, cancellationToken);

                var dispatcher = App.Current?.Dispatcher;
                if (dispatcher is null)
                {
                    Apply(frame);
                    continue;
                }

                await dispatcher.InvokeAsync(() => Apply(frame));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Telemetry collection failed for {Label}", Label);
        }
    }

    private void Apply(SondeTelemetry frame)
    {
        Latest = frame;
        FrameCount++;
        Status = "Decoding";
        _lastFrameAt = DateTimeOffset.UtcNow;
        _recentFrames.Enqueue(_lastFrameAt);

        if (!string.IsNullOrWhiteSpace(frame.SerialNumber))
        {
            SerialNumber = frame.SerialNumber;
        }
    }

    private void OnDecoderDiagnostic(object? sender, string line) =>
        Diagnostic?.Invoke(this, $"[{FrequencyMhz:F3}] {line}");

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        IsRunning = false;

        if (_cts is not null)
        {
            await _cts.CancelAsync();
        }

        if (_pipeline is not null)
        {
            _pipeline.DecoderDiagnostic -= OnDecoderDiagnostic;
            await _pipeline.DisposeAsync();
            _pipeline = null;
        }

        if (_collectTask is not null)
        {
            try
            {
                await _collectTask;
            }
            catch (OperationCanceledException)
            {
            }

            _collectTask = null;
        }

        _cts?.Dispose();
        _cts = null;

        if (_feed is not null)
        {
            _session.Unsubscribe(_feed);
            _feed = null;
        }

        Status = "Stopped";
    }
}

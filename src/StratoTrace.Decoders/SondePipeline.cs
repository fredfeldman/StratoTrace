using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;
using StratoTrace.Dsp;

namespace StratoTrace.Decoders;

public sealed record SondePipelineOptions
{
    public required SondeType SondeType { get; init; }

    public required string DecoderPath { get; init; }

    /// <summary>Sonde frequency in Hz. The offset from the tuned centre is derived per block.</summary>
    public required double SondeFrequencyHz { get; init; }

    /// <summary>Target decoder rate. 48 kHz comfortably covers an RS41's ~9.6 kHz bandwidth.</summary>
    public double DecoderSampleRate { get; init; } = 48_000;

    public bool ErrorCorrection { get; init; } = true;

    public bool Ptu { get; init; } = true;
}

/// <summary>
/// One sonde's receive chain: slice its channel out of the wideband IQ stream, hand the
/// narrowband result to a decoder process, and surface the decoded telemetry.
/// </summary>
public sealed class SondePipeline : IAsyncDisposable
{
    private readonly SondePipelineOptions _options;
    private readonly ILogger _logger;
    private readonly Channel<SondeTelemetry> _telemetry;

    private DecoderProcessHost? _decoder;
    private Task? _forwardTask;
    private ChannelExtractor? _extractor;
    private Complex32[] _output = [];
    private CancellationTokenSource? _cts;
    private Task? _pumpTask;
    private double _configuredCenterFrequency = double.NaN;
    private double _configuredSampleRate = double.NaN;
    private int _decoderRate;
    private int _disposed;

    public SondePipeline(SondePipelineOptions options, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _logger = logger ?? NullLogger.Instance;

        _telemetry = Channel.CreateBounded<SondeTelemetry>(
            new BoundedChannelOptions(256)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = false,
                SingleWriter = true,
            });
    }

    public ChannelReader<SondeTelemetry> Telemetry => _telemetry.Reader;

    /// <summary>Raw decoder stderr, useful for signal-quality and sync diagnostics.</summary>
    public event EventHandler<string>? DecoderDiagnostic;

    public int FramesDecoded => _decoder?.FramesDecoded ?? 0;

    public int RestartCount => _decoder?.RestartCount ?? 0;

    private volatile string? _failure;

    /// <summary>
    /// Why this pipeline has stopped working on its own, or null while it is working: the decoder
    /// kept crashing and was given up, or the receive chain failed.
    /// </summary>
    public string? Failure =>
        _failure ?? (_decoder is { HasGivenUp: true } ? "the decoder kept crashing and was stopped" : null);

    /// <summary>
    /// The rate actually delivered to the decoder. Decimation is integer, so this is the input
    /// rate divided by the decimation factor, not necessarily the requested rate.
    /// </summary>
    public double ActualSampleRate => _extractor?.OutputSampleRate ?? 0;

    public double SondeFrequencyHz => _options.SondeFrequencyHz;

    /// <summary>The sample-rate argument the running decoder was launched with, or 0.</summary>
    internal int DecoderRate => _decoder is null ? 0 : Volatile.Read(ref _decoderRate);

    /// <summary>How many decoder processes this pipeline has launched, for tests.</summary>
    internal int DecoderLaunches { get; private set; }

    public Task StartAsync(ChannelReader<IqBlock> source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        if (!File.Exists(_options.DecoderPath))
        {
            throw new FileNotFoundException(
                $"Decoder for {_options.SondeType} not found. Run native/build-decoders.ps1.",
                _options.DecoderPath);
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Capture the token first: a concurrent StopAsync nulls _cts.
        var token = _cts.Token;
        _pumpTask = Task.Run(() => PumpAsync(source, token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            cts.Dispose();
        }

        var pending = new[]
        {
            Interlocked.Exchange(ref _pumpTask, null),
            Interlocked.Exchange(ref _forwardTask, null),
        };

        foreach (var task in pending)
        {
            if (task is null)
            {
                continue;
            }

            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        var decoder = Interlocked.Exchange(ref _decoder, null);
        if (decoder is not null)
        {
            await decoder.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _telemetry.Writer.TryComplete();
    }

    private async Task PumpAsync(ChannelReader<IqBlock> source, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var block in source.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                using (block)
                {
                    var extractor = EnsureExtractor(block);
                    if (extractor is null)
                    {
                        continue;
                    }

                    var decoder = await EnsureDecoderAsync(extractor, cancellationToken).ConfigureAwait(false);

                    var required = extractor.MaxOutputFor(block.Length);
                    if (_output.Length < required)
                    {
                        _output = new Complex32[required];
                    }

                    var written = extractor.Process(block.Span, _output);
                    if (written > 0)
                    {
                        await decoder.WriteAsync(_output.AsMemory(0, written), cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Pipeline for {Frequency:N0} Hz failed", _options.SondeFrequencyHz);
            _failure = ex.Message;
        }
    }

    /// <summary>
    /// The decoder is launched lazily because its sample-rate argument must match the rate the
    /// channel extractor actually produces, which is only known once the first block arrives.
    /// If the input rate later changes so the extractor produces a different rate, the running
    /// decoder is replaced, since its rate is fixed on its command line.
    /// </summary>
    private async ValueTask<DecoderProcessHost> EnsureDecoderAsync(
        ChannelExtractor extractor, CancellationToken cancellationToken)
    {
        var rate = (int)Math.Round(extractor.OutputSampleRate);

        if (_decoder is not null)
        {
            if (_decoderRate == rate)
            {
                return _decoder;
            }

            _logger.LogInformation(
                "Decoder rate changing from {Old:N0} to {New:N0} S/s; relaunching {Type} decoder",
                _decoderRate, rate, _options.SondeType);
            await RetireDecoderAsync().ConfigureAwait(false);
        }

        var decoder = new DecoderProcessHost(
            new DecoderProcessOptions
            {
                SondeType = _options.SondeType,
                ExecutablePath = _options.DecoderPath,
                SampleRate = rate,
                // The channel is already centred by the extractor, so no further rotation.
                NormalizedOffset = 0.0,
                ErrorCorrection = _options.ErrorCorrection,
                Ptu = _options.Ptu,
                FrequencyHz = (int)Math.Round(_options.SondeFrequencyHz),
            },
            _logger);

        decoder.DiagnosticReceived += (_, line) => DecoderDiagnostic?.Invoke(this, line);

        await decoder.StartAsync(cancellationToken).ConfigureAwait(false);

        Volatile.Write(ref _decoderRate, rate);
        _decoder = decoder;
        DecoderLaunches++;
        _forwardTask = Task.Run(() => ForwardTelemetryAsync(decoder, cancellationToken), CancellationToken.None);

        _logger.LogInformation("Decoder for {Type} started at {Rate:N0} S/s", _options.SondeType, rate);

        return decoder;
    }

    private async Task RetireDecoderAsync()
    {
        var decoder = Interlocked.Exchange(ref _decoder, null);
        var forward = Interlocked.Exchange(ref _forwardTask, null);

        if (decoder is not null)
        {
            // Disposing completes its telemetry channel, which ends the forwarding loop.
            await decoder.DisposeAsync().ConfigureAwait(false);
        }

        if (forward is not null)
        {
            try
            {
                await forward.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private async Task ForwardTelemetryAsync(DecoderProcessHost decoder, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var telemetry in decoder.Telemetry.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                _telemetry.Writer.TryWrite(telemetry);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private double _warnedCenterFrequency = double.NaN;
    private double _warnedSampleRate = double.NaN;
    private volatile bool _isOutsideWindow;

    /// <summary>The radio is tuned so that this sonde's frequency is outside what it receives.</summary>
    public bool IsOutsideWindow
    {
        get => _isOutsideWindow;
        private set => _isOutsideWindow = value;
    }

    private ChannelExtractor? EnsureExtractor(IqBlock block)
    {
        // Rebuild whenever the radio retunes, since the channel offset moves with it, and whenever
        // the input rate changes, since the decimation and output rate depend on it.
        if (_extractor is not null
            && Math.Abs(block.CenterFrequency - _configuredCenterFrequency) < 1
            && Math.Abs(block.SampleRate - _configuredSampleRate) < 1)
        {
            return _extractor;
        }

        var offset = _options.SondeFrequencyHz - block.CenterFrequency;
        var halfSpan = block.SampleRate / 2;

        if (Math.Abs(offset) > halfSpan)
        {
            // Every block lands here until the radio is retuned; say so once per tuning, not
            // dozens of times a second.
            if (Math.Abs(block.CenterFrequency - _warnedCenterFrequency) >= 1
                || Math.Abs(block.SampleRate - _warnedSampleRate) >= 1)
            {
                _warnedCenterFrequency = block.CenterFrequency;
                _warnedSampleRate = block.SampleRate;
                _logger.LogWarning(
                    "Sonde at {Sonde:N0} Hz is outside the tuned span {Center:N0} +/- {Half:N0} Hz",
                    _options.SondeFrequencyHz, block.CenterFrequency, halfSpan);
            }

            IsOutsideWindow = true;
            return null;
        }

        IsOutsideWindow = false;
        _warnedCenterFrequency = double.NaN;

        // A narrowband source (a saved capture, or an SDR running slower than the requested
        // decoder rate) cannot be upsampled, so fall back to passing it through unchanged.
        var targetRate = Math.Min(_options.DecoderSampleRate, block.SampleRate);

        _extractor = new ChannelExtractor(block.SampleRate, offset, targetRate);
        _configuredCenterFrequency = block.CenterFrequency;
        _configuredSampleRate = block.SampleRate;

        _logger.LogInformation(
            "Channel at {Offset:N0} Hz offset, decimation {Decimation}, decoder rate {Rate:N0} S/s",
            offset, _extractor.Decimation, _extractor.OutputSampleRate);

        return _extractor;
    }
}

using System.Collections.ObjectModel;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StratoTrace.Core;
using StratoTrace.Data;
using StratoTrace.Data.AeroHub;
using StratoTrace.Data.SondeHub;
using StratoTrace.Decoders;

namespace StratoTrace.App.Services;

/// <summary>
/// Runs several sonde decoders at once off the one shared IQ stream. Each sonde in the tuned
/// window gets its own <see cref="DecodeChannel"/>; the radio is still opened only once.
/// </summary>
public sealed class MultiDecodeService : IAsyncDisposable
{
    /// <summary>Two decoders can occupy a whole core between them, so leave headroom for the UI.</summary>
    private static readonly int DefaultMaxChannels = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    private readonly RadioSession _session;
    private readonly DecoderCatalog _catalog;
    private readonly SondeTrackService _tracks;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SondeHubUploader _sondeHub;
    private readonly AeroHubSondeFeed _aeroHub;
    private readonly ILogger<MultiDecodeService> _logger;
    private readonly DispatcherTimer _statsTimer;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public MultiDecodeService(
        RadioSession session,
        DecoderCatalog catalog,
        SondeTrackService tracks,
        IServiceScopeFactory scopeFactory,
        SondeHubUploader sondeHub,
        AeroHubSondeFeed aeroHub,
        ILogger<MultiDecodeService> logger)
    {
        _sondeHub = sondeHub;
        _aeroHub = aeroHub;
        _session = session;
        _catalog = catalog;
        _tracks = tracks;
        _scopeFactory = scopeFactory;
        _logger = logger;

        _statsTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _statsTimer.Tick += (_, _) =>
        {
            foreach (var channel in Channels)
            {
                channel.RefreshStatistics();
            }
        };
    }

    public ObservableCollection<DecodeChannel> Channels { get; } = [];

    public int MaxChannels { get; set; } = DefaultMaxChannels;

    public event EventHandler<string>? Diagnostic;

    /// <summary>Raised whenever a channel starts or stops, so views can refresh command state.</summary>
    public event EventHandler? ChannelsChanged;

    public bool IsDecoding => Channels.Count > 0;

    /// <summary>
    /// Why the most recent <see cref="StartChannelAsync"/> or <see cref="ClassifyAsync"/> call
    /// returned null, for the caller to show; null after one that succeeded.
    /// </summary>
    public string? LastFailure { get; private set; }

    /// <summary>
    /// Starts decoding one sonde. Returns null when the frequency is already covered, the
    /// decoder is missing, or the channel budget is used up.
    /// </summary>
    public async Task<DecodeChannel?> StartChannelAsync(SondeType sondeType, double frequencyMhz)
    {
        await _gate.WaitAsync();
        try
        {
            LastFailure = null;
            if (!_session.IsStreaming)
            {
                Fail("Start the radio on the Radio tab first.");
                return null;
            }

            if (Channels.Count >= MaxChannels)
            {
                Fail($"Channel limit reached ({MaxChannels}). Stop one before adding another.");
                return null;
            }

            // Two decoders on the same signal would fight over nothing useful.
            if (Channels.Any(c => Math.Abs(c.FrequencyMhz - frequencyMhz) < 0.002))
            {
                Fail($"{frequencyMhz:F4} MHz is already being decoded.");
                return null;
            }

            if (!IsWithinWindow(frequencyMhz, out var reason))
            {
                Fail(reason);
                return null;
            }

            var executable = _catalog.FindExecutable(sondeType);
            if (executable is null)
            {
                Fail($"No decoder built for {sondeType}.");
                return null;
            }

            var channel = new DecodeChannel(
                sondeType, frequencyMhz, executable, _session, OnTelemetryAsync, _logger)
            {
                Warning = CentreSpikeWarning(frequencyMhz),
            };
            channel.Diagnostic += (_, line) => Diagnostic?.Invoke(this, line);

            try
            {
                await channel.StartAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to start decoding {Type} at {Freq} MHz", sondeType, frequencyMhz);
                await channel.DisposeAsync();
                Fail($"Start failed: {ex.Message}");
                return null;
            }

            Channels.Add(channel);
            _statsTimer.Start();
            ChannelsChanged?.Invoke(this, EventArgs.Empty);

            _logger.LogInformation("Decoding {Type} at {Freq:F4} MHz ({Count} channel(s) active)",
                sondeType, frequencyMhz, Channels.Count);

            if (channel.Warning is { } warning)
            {
                _logger.LogWarning("{Warning}", warning);
                Diagnostic?.Invoke(this, warning);
            }

            return channel;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopChannelAsync(DecodeChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);

        await _gate.WaitAsync();
        try
        {
            Channels.Remove(channel);
            await channel.DisposeAsync();

            if (Channels.Count == 0)
            {
                _statsTimer.Stop();
            }

            ChannelsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAllAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var channels = Channels.ToArray();
            if (channels.Length == 0)
            {
                // Nothing to stop. Also keeps the host's disposal, which runs on a worker thread
                // after the window has already stopped everything, away from UI-bound state.
                return;
            }

            Channels.Clear();
            _statsTimer.Stop();

            foreach (var channel in channels)
            {
                await channel.DisposeAsync();
            }

            ChannelsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Identifies the sonde type on a frequency in the tuned window by recording a few seconds
    /// of it and running dft_detect. Returns null, after reporting why, when it can't be identified.
    /// </summary>
    public async Task<SondeType?> ClassifyAsync(double frequencyMhz, CancellationToken cancellationToken = default)
    {
        LastFailure = null;
        if (!_session.IsStreaming)
        {
            Fail("Start the radio on the Radio tab first.");
            return null;
        }

        if (!IsWithinWindow(frequencyMhz, out var reason))
        {
            Fail(reason);
            return null;
        }

        var dftDetect = _catalog.FindDftDetect();
        if (dftDetect is null)
        {
            Fail("dft_detect is not built, so signals can't be identified. Run native/build-decoders.ps1.");
            return null;
        }

        var feed = _session.Subscribe(capacity: 64);
        try
        {
            // A stalled stream must not leave the button spinning for ever.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(SondeClassifier.DefaultDuration + TimeSpan.FromSeconds(15));

            var detection = await new SondeClassifier(dftDetect, _logger)
                .ClassifyAsync(feed, frequencyMhz * 1e6, cancellationToken: timeout.Token);

            if (detection is null)
            {
                Fail($"No sonde recognised at {frequencyMhz:F4} MHz.");
                return null;
            }

            Report($"{frequencyMhz:F4} MHz identified as {detection.Type} (score {detection.Score:F2}).");
            return detection.Type;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not classify {Frequency:F4} MHz", frequencyMhz);
            Fail($"Could not identify {frequencyMhz:F4} MHz: {ex.Message}");
            return null;
        }
        finally
        {
            _session.Unsubscribe(feed);
        }
    }

    /// <summary>
    /// A decoder started on the centre of a radio without DC offset correction (HackRF) is
    /// usually aimed at the radio's own spike, not a sonde: "Use radio centre" puts it there.
    /// It still starts, as a strong sonde can decode there, but the user is told why it may not.
    /// </summary>
    private string? CentreSpikeWarning(double frequencyMhz) =>
        _session.Device?.Capabilities.IsOnCentreSpike(_session.CenterFrequency, frequencyMhz * 1e6) == true
            ? $"Warning: {frequencyMhz:F4} MHz is on the radio's centre frequency, where this radio has a DC spike " +
              "that can hide a sonde. If nothing decodes, retune so the sonde is at least 50 kHz off-centre " +
              "(\"Tune here\" on the Radio tab does this)."
            : null;

    /// <summary>A sonde outside the tuned window cannot be extracted, however strong it is.</summary>
    private bool IsWithinWindow(double frequencyMhz, out string reason)
    {
        var centerMhz = _session.CenterFrequency / 1e6;
        var halfSpanMhz = _session.SampleRate / 2e6;
        var offsetMhz = Math.Abs(frequencyMhz - centerMhz);

        // The band edges are unusable after filtering, so keep a little clear.
        if (offsetMhz > halfSpanMhz * 0.95)
        {
            reason = $"{frequencyMhz:F4} MHz is outside the tuned window " +
                     $"({centerMhz - halfSpanMhz:F3}-{centerMhz + halfSpanMhz:F3} MHz).";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private async Task OnTelemetryAsync(
        SondeTelemetry frame, DecodeChannel channel, CancellationToken cancellationToken)
    {
        // A replayed recording is decoded and shown like live reception, but it is old data: it is
        // kept out of the flight history and the catalogue, and uploading it to SondeHub would put
        // a past flight back on the live map.
        if (_session.IsReplaying)
        {
            _tracks.Publish(frame with { IsReplayed = true });
            return;
        }

        _tracks.Publish(frame);
        _sondeHub.Enqueue(frame, channel.FrequencyMhz);
        _aeroHub.Publish(frame, channel.FrequencyMhz);

        // Prefer the frequency the sonde reports it transmits on; the tuned channel can be a few
        // kHz off, and the catalogue is used to find this sonde again.

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<SondeCatalog>();
            await catalog.RecordAsync(
                frame,
                (int)Math.Round((frame.TransmitFrequencyMhz ?? channel.FrequencyMhz) * 1000),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The catalogue is a convenience; never let it interrupt decoding.
            _logger.LogWarning(ex, "Could not record {Serial} in the catalogue", frame.SerialNumber);
        }
    }

    private void Fail(string message)
    {
        LastFailure = message;
        Report(message);
    }

    /// <summary>Logs a line and shows it in the Decode tab's diagnostics.</summary>
    internal void Report(string message)
    {
        _logger.LogInformation("{Message}", message);
        Diagnostic?.Invoke(this, message);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAllAsync();
        _gate.Dispose();
    }
}

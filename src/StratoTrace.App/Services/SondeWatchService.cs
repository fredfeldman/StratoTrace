using Microsoft.Extensions.Logging;
using StratoTrace.Core;
using StratoTrace.Dsp;

namespace StratoTrace.App.Services;

/// <summary>
/// Watches the tuned window for sondes that start transmitting while StratoTrace runs. The Radio
/// tab scans the window every <see cref="Interval"/> and hands the signals it finds here; each new
/// one is identified with dft_detect, one at a time, and then either decoded straight away or
/// offered on the Radio tab. Decoders the watch started are stopped again once their sonde has
/// gone quiet, so a long watch never fills up the channel limit with landed sondes.
/// </summary>
public sealed class SondeWatchService
{
    /// <summary>How often the window is scanned for new signals.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private readonly MultiDecodeService _decoders;
    private readonly RadioSession _session;
    private readonly ILogger<SondeWatchService> _logger;
    private readonly SondeWatchPlanner _planner = new();
    private readonly HashSet<DecodeChannel> _started = [];
    private bool _busy;

    public SondeWatchService(MultiDecodeService decoders, RadioSession session, ILogger<SondeWatchService> logger)
    {
        _decoders = decoders;
        _session = session;
        _logger = logger;
    }

    /// <summary>Scan for new signals at all.</summary>
    public bool IsEnabled { get; set; }

    /// <summary>Start a decoder for each new sonde, rather than only listing it.</summary>
    public bool DecodeAutomatically { get; set; }

    /// <summary>True while a round of identifying new signals is still running.</summary>
    public bool IsBusy => _busy;

    /// <summary>A short line for the Radio tab saying what the watch last did.</summary>
    public event EventHandler<string>? StatusChanged;

    /// <summary>A sonde was identified but not decoded, because automatic decoding is off or no channel is free.</summary>
    public event EventHandler<CarrierCandidate>? SondeFound;

    /// <summary>
    /// Was this channel started by the watch? Those are the ones it stops again when they go quiet;
    /// decoders started by hand are left alone.
    /// </summary>
    public bool Started(DecodeChannel channel) => _started.Contains(channel);

    /// <summary>
    /// Takes on a decoder restarted after the radio came back, which the watch had started before
    /// it dropped out, so it is still stopped again if it goes quiet.
    /// </summary>
    public void Adopt(DecodeChannel channel) => _started.Add(channel);

    /// <summary>The radio was stopped or retuned: every signal is worth a fresh look.</summary>
    public void Reset()
    {
        _planner.Reset();
        _started.Clear();
    }

    /// <summary>
    /// Takes the signals one scan of the window found, identifies the new ones and starts or
    /// offers decoders for them. Runs on the UI thread; a round that is still identifying signals
    /// when the next scan arrives makes that scan be skipped.
    /// </summary>
    public async Task ConsiderAsync(IReadOnlyList<CarrierCandidate> found)
    {
        if (_busy || !IsEnabled || !_session.IsStreaming)
        {
            return;
        }

        _busy = true;
        try
        {
            await RetireQuietChannelsAsync();

            var fresh = _planner.NewSignals(
                found, _decoders.Channels.Select(channel => channel.FrequencyMhz * 1e6), Now());

            if (fresh.Count == 0)
            {
                Status(_decoders.Channels.Count == 0
                    ? $"Watching for sondes: nothing new at {Now().ToLocalTime():HH:mm}."
                    : $"Watching for sondes: nothing new at {Now().ToLocalTime():HH:mm}; {_decoders.Channels.Count} decoding.");
                return;
            }

            foreach (var candidate in fresh)
            {
                if (!IsEnabled || !_session.IsStreaming)
                {
                    return;
                }

                await ConsiderAsync(candidate);
            }
        }
        catch (Exception ex)
        {
            // The watch is a background helper: a failure must not take the Radio tab with it.
            _logger.LogError(ex, "Watching for new sondes failed");
            Status($"Watching for sondes failed: {ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task ConsiderAsync(CarrierCandidate candidate)
    {
        var mhz = candidate.FrequencyHz / 1e6;
        var full = _decoders.Channels.Count >= _decoders.MaxChannels;

        Status($"New signal at {mhz:F4} MHz, identifying it...");
        var type = await _decoders.ClassifyAsync(mhz);
        if (type is null)
        {
            _planner.Unrecognised(candidate.FrequencyHz, Now());
            Status($"Watching for sondes: the signal at {mhz:F4} MHz is not a sonde I recognise.");
            return;
        }

        var found = candidate with { SondeType = type };
        if (!DecodeAutomatically || full)
        {
            // Offered, not decoded: don't identify it again on every scan.
            _planner.Unrecognised(candidate.FrequencyHz, Now());
            SondeFound?.Invoke(this, found);
            Status(full
                ? $"New {type} at {mhz:F4} MHz, but all {_decoders.MaxChannels} decoders are busy."
                : $"New {type} at {mhz:F4} MHz. Decode it from the list, or turn on automatic decoding.");
            return;
        }

        var channel = await _decoders.StartChannelAsync(type.Value, mhz);
        if (channel is null)
        {
            _planner.Unrecognised(candidate.FrequencyHz, Now());
            SondeFound?.Invoke(this, found);
            Status($"New {type} at {mhz:F4} MHz, but its decoder didn't start: {_decoders.LastFailure}");
            return;
        }

        _started.Add(channel);
        _logger.LogInformation("Watch started decoding {Type} at {Frequency:F4} MHz", type, mhz);
        Status($"New {type} at {mhz:F4} MHz: decoding it ({_decoders.Channels.Count} active).");
    }

    /// <summary>
    /// Stops decoders the watch started that decode nothing: their sonde landed or went out of
    /// range, the signal was never a sonde after all, or the decoder kept crashing.
    /// </summary>
    private async Task RetireQuietChannelsAsync()
    {
        _started.RemoveWhere(channel => !_decoders.Channels.Contains(channel));

        var now = Now();
        foreach (var channel in _started.ToArray())
        {
            var reason = !channel.IsRunning
                ? "its decoder stopped"
                : _planner.RetireReason(channel.StartedAt, channel.LastFrameAt, now);

            if (reason is null)
            {
                continue;
            }

            _started.Remove(channel);
            _planner.Retired(channel.FrequencyMhz * 1e6, now);
            await _decoders.StopChannelAsync(channel);

            var serial = channel.SerialNumber is "-" ? string.Empty : $" ({channel.SerialNumber})";
            _logger.LogInformation("Watch stopped {Label}{Serial}: {Reason}", channel.Label, serial, reason);
            _decoders.Report($"Stopped {channel.Label}{serial}: {reason}.");
        }
    }

    private void Status(string message) => StatusChanged?.Invoke(this, message);

    private static DateTimeOffset Now() => DateTimeOffset.UtcNow;
}

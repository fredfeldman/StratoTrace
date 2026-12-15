using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using StratoTrace.App.Services;
using StratoTrace.Core;
using StratoTrace.Decoders;

namespace StratoTrace.App.ViewModels;

public sealed partial class DecodeViewModel : ObservableObject, IAsyncDisposable
{
    private const int MaxHistoryRows = 500;

    private readonly RadioSession _session;
    private readonly DecoderCatalog _catalog;
    private readonly MultiDecodeService _decoders;
    private readonly SondeTuningService _tuning;
    private readonly ILogger<DecodeViewModel> _logger;
    private readonly DispatcherTimer _statsTimer;

    public DecodeViewModel(
        RadioSession session,
        DecoderCatalog catalog,
        MultiDecodeService decoders,
        SondeTuningService tuning,
        SondeAudioService audio,
        ILogger<DecodeViewModel> logger)
    {
        _session = session;
        _audio = audio;
        _audio.Volume = Volume / 100;
        _audio.Ended += (_, reason) => App.Current?.Dispatcher.InvokeAsync(() =>
        {
            IsListening = false;
            ListenStatus = reason;
        });
        _catalog = catalog;
        _decoders = decoders;
        _tuning = tuning;
        _logger = logger;

        _tuning.TuneRequested += (_, e) =>
        {
            FrequencyMhz = e.FrequencyMhz;
            if (SondeTypes.Contains(e.SondeType))
            {
                SelectedSondeType = e.SondeType;
            }
        };

        _decoders.Diagnostic += (_, line) => AddDiagnostic(line);
        _decoders.ChannelsChanged += (_, _) => App.Current?.Dispatcher.InvokeAsync(RefreshCommandState);

        // Channels can be started from the Radio tab too, so follow the shared collection rather
        // than only the channels this view started.
        _decoders.Channels.CollectionChanged += (_, _) => SyncChannelSubscriptions();
        SyncChannelSubscriptions();

        foreach (var type in _catalog.AvailableTypes().OrderBy(type => type.ToString()))
        {
            SondeTypes.Add(type);
        }

        SelectedSondeType = SondeTypes.Contains(SondeType.Rs41)
            ? SondeType.Rs41
            : SondeTypes.FirstOrDefault();

        DecoderStatus = SondeTypes.Count == 0
            ? "No decoders found. Run native/build-decoders.ps1 to build them."
            : $"{SondeTypes.Count} decoder(s) available, up to {_decoders.MaxChannels} at once";

        _statsTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _statsTimer.Tick += (_, _) => RefreshStatistics();
        _statsTimer.Start();
    }

    public ObservableCollection<SondeType> SondeTypes { get; } = [];

    /// <summary>Every sonde currently being decoded, one row each.</summary>
    public ObservableCollection<DecodeChannel> Channels => _decoders.Channels;

    /// <summary>Newest frame first, merged across all channels.</summary>
    public ObservableCollection<SondeTelemetry> Frames { get; } = [];

    public ObservableCollection<string> Diagnostics { get; } = [];

    public int ActiveChannelCount => _decoders.Channels.Count;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private SondeType _selectedSondeType;

    [ObservableProperty]
    private double _frequencyMhz = 405.810;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopSelectedCommand))]
    private DecodeChannel? _selectedChannel;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopAllCommand))]
    private bool _isDecoding;

    [ObservableProperty]
    private string _status = "Idle";

    [ObservableProperty]
    private string _decoderStatus = string.Empty;

    [ObservableProperty]
    private SondeTelemetry? _latest;

    [ObservableProperty]
    private int _frameCount;

    /// <summary>Plays the selected decoder's sonde on the sound device.</summary>
    [ObservableProperty]
    private bool _isListening;

    /// <summary>0-100.</summary>
    [ObservableProperty]
    private double _volume = 50;

    [ObservableProperty]
    private bool _isMuted;

    [ObservableProperty]
    private string _listenStatus = string.Empty;

    private readonly SondeAudioService _audio;
    private readonly SemaphoreSlim _listenGate = new(1, 1);

    partial void OnIsListeningChanged(bool value) => _ = UpdateListeningAsync();

    partial void OnVolumeChanged(double value) => _audio.Volume = value / 100;

    partial void OnIsMutedChanged(bool value) => _audio.IsMuted = value;

    /// <summary>
    /// Points the sound at the selected decoder's sonde (or the only one running), follows the
    /// selection when it changes, and stops when there is nothing to hear.
    /// </summary>
    private async Task UpdateListeningAsync()
    {
        await _listenGate.WaitAsync();
        try
        {
            if (!IsListening)
            {
                await _audio.StopAsync();
                ListenStatus = string.Empty;
                return;
            }

            var target = SelectedChannel is { } selected && _decoders.Channels.Contains(selected)
                ? selected
                : _decoders.Channels.FirstOrDefault();
            if (target is null)
            {
                await _audio.StopAsync();
                ListenStatus = "Start a decoder to hear its sonde.";
                return;
            }

            if (_audio.FrequencyMhz == target.FrequencyMhz)
            {
                return;
            }

            try
            {
                await _audio.ListenAsync(target.FrequencyMhz);
                ListenStatus = $"Listening to {target.Label}";
            }
            catch (Exception ex) when (ex is InvalidOperationException)
            {
                _logger.LogWarning(ex, "Could not listen");
                ListenStatus = $"Can't listen: {ex.Message}";
                IsListening = false;
            }
        }
        finally
        {
            _listenGate.Release();
        }
    }

    private bool CanStart() =>
        SondeTypes.Count > 0
        && _catalog.FindExecutable(SelectedSondeType) is not null
        && _decoders.Channels.Count < _decoders.MaxChannels;

    /// <summary>Adds a decoder for the entered frequency; existing channels keep running.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        var channel = await _decoders.StartChannelAsync(SelectedSondeType, FrequencyMhz);
        if (channel is null)
        {
            Status = _decoders.LastFailure ?? "Could not start decoding.";
            return;
        }

        SelectedChannel = channel;
        RefreshCommandState();
        Status = channel.Warning ?? $"Decoding {_decoders.Channels.Count} sonde(s)";
    }

    private bool CanStopSelected() => SelectedChannel is not null;

    [RelayCommand(CanExecute = nameof(CanStopSelected))]
    private async Task StopSelectedAsync()
    {
        var channel = SelectedChannel;
        if (channel is null)
        {
            return;
        }

        await _decoders.StopChannelAsync(channel);
        SelectedChannel = _decoders.Channels.FirstOrDefault();
        RefreshCommandState();
    }

    private bool CanStopAll() => _decoders.Channels.Count > 0;

    [RelayCommand(CanExecute = nameof(CanStopAll))]
    private async Task StopAllAsync()
    {
        await _decoders.StopAllAsync();
        SelectedChannel = null;
        RefreshCommandState();
        Status = FrameCount > 0 ? $"Stopped after {FrameCount} frame(s)" : "Stopped";
    }

    /// <summary>Copies the frequency the Radio tab is tuned to.</summary>
    [RelayCommand]
    private void UseRadioFrequency()
    {
        if (_session.Device is not null)
        {
            FrequencyMhz = _session.CenterFrequency / 1e6;
        }
    }

    public void ApplySettings(AppSettings settings)
    {
        FrequencyMhz = settings.DecodeFrequencyMhz ?? FrequencyMhz;
        Volume = settings.AudioVolume is { } volume ? Math.Clamp(volume, 0, 100) : Volume;
        IsMuted = settings.AudioMuted ?? IsMuted;
        if (Enum.TryParse<SondeType>(settings.DecodeSondeType, out var type) && SondeTypes.Contains(type))
        {
            SelectedSondeType = type;
        }
    }

    public AppSettings CaptureSettings(AppSettings settings) => settings with
    {
        DecodeFrequencyMhz = FrequencyMhz,
        DecodeSondeType = SelectedSondeType.ToString(),
        AudioVolume = Volume,
        AudioMuted = IsMuted,
    };

    private readonly HashSet<DecodeChannel> _subscribed = [];

    private void SyncChannelSubscriptions()
    {
        foreach (var channel in _subscribed.Where(c => !_decoders.Channels.Contains(c)).ToArray())
        {
            channel.PropertyChanged -= OnChannelPropertyChanged;
            _subscribed.Remove(channel);
        }

        foreach (var channel in _decoders.Channels)
        {
            if (_subscribed.Add(channel))
            {
                channel.PropertyChanged += OnChannelPropertyChanged;
            }
        }
    }

    private void OnChannelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DecodeChannel.Latest)
            || sender is not DecodeChannel { Latest: { } frame })
        {
            return;
        }

        // The panel shows the selected sonde; with several decoding, any other would flicker in.
        if (SelectedChannel is null || ReferenceEquals(sender, SelectedChannel))
        {
            Latest = frame;
        }

        Frames.Insert(0, frame);
        FrameCount++;

        while (Frames.Count > MaxHistoryRows)
        {
            Frames.RemoveAt(Frames.Count - 1);
        }
    }

    private void AddDiagnostic(string line) =>
        App.Current?.Dispatcher.InvokeAsync(() =>
        {
            Diagnostics.Insert(0, $"{DateTimeOffset.Now:HH:mm:ss}  {line}");
            while (Diagnostics.Count > 100)
            {
                Diagnostics.RemoveAt(Diagnostics.Count - 1);
            }
        });

    private void RefreshCommandState()
    {
        IsDecoding = _decoders.Channels.Count > 0;
        StartCommand.NotifyCanExecuteChanged();
        StopAllCommand.NotifyCanExecuteChanged();
        StopSelectedCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ActiveChannelCount));

        // The sonde being heard may have stopped decoding.
        if (IsListening)
        {
            _ = UpdateListeningAsync();
        }
    }

    partial void OnSelectedChannelChanged(DecodeChannel? value)
    {
        if (IsListening)
        {
            _ = UpdateListeningAsync();
        }

        if (value?.Latest is { } frame)
        {
            Latest = frame;
        }
    }

    private void RefreshStatistics()
    {
        var channels = _decoders.Channels;
        if (channels.Count == 0)
        {
            // Stopping the radio stops every decoder; don't leave "Decoding" on show.
            if (Status.StartsWith("Decoding", StringComparison.Ordinal))
            {
                Status = _session.IsStreaming
                    ? "Stopped"
                    : "Stopped: the radio was stopped. Start it on the Radio tab, then add decoders again.";
            }

            return;
        }

        var summary = $"Decoding {channels.Count} sonde(s), {FrameCount} frame(s)";

        // Keep the reason a decoder is not working in view; the plain count would hide it.
        if (channels.FirstOrDefault(channel => !channel.IsRunning) is { } stopped)
        {
            summary += $". {stopped.Label}: {stopped.Status}";
        }
        else if (channels.FirstOrDefault(channel => channel.Warning is not null && channel.FrameCount == 0) is { } warned)
        {
            summary += $". {warned.Warning}";
        }

        Status = summary;
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        // Runs once, from MainWindow.Closing on the UI thread; see RadioViewModel.DisposeAsync.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _statsTimer.Stop();
        await _decoders.StopAllAsync();
    }
}

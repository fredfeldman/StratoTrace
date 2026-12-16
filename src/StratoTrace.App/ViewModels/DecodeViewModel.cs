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
        ListenViewModel listen,
        ILogger<DecodeViewModel> logger)
    {
        _session = session;
        Listen = listen;
        _catalog = catalog;
        _decoders = decoders;
        _tuning = tuning;
        _logger = logger;

        // The frequency box is the shared tuning frequency, also set from the Radio tab's spectrum.
        _frequencyMhz = tuning.TuningMhz;
        _tuning.TuningChanged += (_, mhz) =>
        {
            _followingTuning = true;
            try
            {
                FrequencyMhz = mhz;
            }
            finally
            {
                _followingTuning = false;
            }
        };

        _tuning.TuneRequested += (_, e) =>
        {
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

    /// <summary>Listen, volume and mute, shared with the Radio tab.</summary>
    public ListenViewModel Listen { get; }

    private bool _followingTuning;

    partial void OnFrequencyMhzChanged(double value)
    {
        if (!_followingTuning)
        {
            _tuning.SetTuning(value);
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

    public void ApplySettings(AppSettings settings)
    {
        // The frequency comes from the Radio tab's saved tuning frequency.
        Listen.ApplySettings(settings);
        if (Enum.TryParse<SondeType>(settings.DecodeSondeType, out var type) && SondeTypes.Contains(type))
        {
            SelectedSondeType = type;
        }
    }

    public AppSettings CaptureSettings(AppSettings settings) => Listen.CaptureSettings(settings with
    {
        DecodeFrequencyMhz = FrequencyMhz,
        DecodeSondeType = SelectedSondeType.ToString(),
    });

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
    }

    partial void OnSelectedChannelChanged(DecodeChannel? value)
    {
        // Picking a decoder tunes to its sonde, so Listen plays it and the spectrum marks it.
        if (value is not null)
        {
            FrequencyMhz = value.FrequencyMhz;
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

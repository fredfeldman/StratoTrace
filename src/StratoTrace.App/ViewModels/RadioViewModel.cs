using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Channels;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using StratoTrace.App.Services;
using StratoTrace.Core;
using StratoTrace.Dsp;
using StratoTrace.Sdr;
using StratoTrace.Sdr.Sdrplay;
using StratoTrace.Sdr.Simulation;

namespace StratoTrace.App.ViewModels;

public sealed partial class RadioViewModel : ObservableObject, IAsyncDisposable
{
    private const int FftSize = 2048;
    private const int WaterfallRows = 200;

    private readonly RadioSession _session;
    private readonly IqRecorder _recorder;
    private readonly SondeTuningService _tuning;
    private readonly BandScanService _bandScan;
    private readonly MultiDecodeService _decoders;
    private readonly ILogger<RadioViewModel> _logger;
    private readonly SpectrumAnalyzer _analyzer = new(FftSize, WindowFunction.BlackmanHarris);
    private readonly CarrierDetector _detector = new();
    private readonly float[] _spectrumScratch = new float[FftSize];
    private readonly WindowScan _windowScan = new(FftSize);
    private readonly WindowScan _watchScan = new(FftSize);
    private readonly SondeWatchService _watch;
    private readonly SdrplayOptions _sdrplay;
    private readonly DispatcherTimer _watchTimer;
    private readonly DispatcherTimer _renderTimer;
    private readonly DispatcherTimer _recordingTimer;
    private readonly DispatcherTimer _levelTimer;

    private CancellationTokenSource? _bandScanCts;

    private IRadioDevice? _device;
    private ChannelReader<IqBlock>? _spectrumFeed;
    private CancellationTokenSource? _pumpCts;
    private Task? _pumpTask;
    private CancellationTokenSource? _reconnectCts;
    private DateTimeOffset _lastReconnectAt = DateTimeOffset.MinValue;
    private int _lastReconnectAttempt;
    private double[] _sampleRateOptions = [.. DefaultSampleRates];
    private string? _preferredDeviceString;

    // The rates the last radio opened offered, remembered so they can be chosen before Start.
    private double[]? _knownSampleRates;
    private string? _knownSampleRatesDevice;

    // The antennas each radio offered when it was opened, so they can be chosen before Start.
    private readonly Dictionary<string, IReadOnlyList<string>> _knownAntennas = [];

    /// <summary>
    /// Rates offered before a radio has ever been opened. Most SDRs support most of these; the
    /// radio's own list replaces them when it opens, and an unsupported choice moves to the
    /// nearest one it has.
    /// </summary>
    private static readonly double[] DefaultSampleRates =
        [1.024e6, 1.536e6, 1.92e6, 2.0e6, 2.048e6, 2.4e6, 2.5e6, 3.0e6, 3.2e6, 4.0e6, 5.0e6, 6.0e6, 8.0e6, 10.0e6];

    // The live radio's frequency and rate while a replay or the simulator has taken them over,
    // so they are restored afterwards and are what gets saved.
    private double? _liveFrequencyMhz;
    private double? _liveSampleRate;

    // A sonde frequency asked for before the radio was open. Whether it must be moved off the
    // centre spike is only known once the radio's capabilities are.
    private double? _pendingSondeMhz;
    private bool _tuningToSonde;
    private bool _applyingSettings;
    private volatile bool _spectrumDirty;

    public RadioViewModel(
        RadioSession session,
        IqRecorder recorder,
        SondeTuningService tuning,
        BandScanService bandScan,
        MultiDecodeService decoders,
        SondeWatchService watch,
        SdrplayOptions sdrplay,
        ListenViewModel listen,
        ILogger<RadioViewModel> logger)
    {
        Listen = listen;
        _watch = watch;
        _sdrplay = sdrplay;
        _session = session;
        _recorder = recorder;
        _tuning = tuning;
        _bandScan = bandScan;
        _decoders = decoders;
        _logger = logger;
        _selectedSimulation = SimulationChoices[0];

        // The tuning frequency is shared with the Decode tab; wherever it is set, keep it in the
        // radio's window and off the DC spike at the centre.
        _tuningFrequencyMhz = tuning.TuningMhz;
        tuning.TuningChanged += (_, mhz) => OnTuningChanged(mhz);

        // A band sweep retunes the radio, which would cut every running decoder off its sonde.
        decoders.ChannelsChanged += (_, _) =>
            App.Current?.Dispatcher.InvokeAsync(ScanBandCommand.NotifyCanExecuteChanged);

        Candidates.CollectionChanged += (_, _) => DecodeAllCandidatesCommand.NotifyCanExecuteChanged();

        // Every so often, look for sondes that have started transmitting since the last look.
        _watchTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = SondeWatchService.Interval };
        _watchTimer.Tick += (_, _) => RequestWatchScan();
        watch.StatusChanged += (_, message) => App.Current?.Dispatcher.InvokeAsync(() => WatchStatus = message);
        watch.SondeFound += (_, candidate) => App.Current?.Dispatcher.InvokeAsync(() => OfferCandidate(candidate));

        SpectrumDb = new double[FftSize];
        Waterfall = new double[WaterfallRows, FftSize];
        Array.Fill(SpectrumDb, -120d);

        // Decouple the render rate from the sample rate; the SDR delivers far faster than the eye needs.
        _renderTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };
        _renderTimer.Tick += (_, _) =>
        {
            if (_spectrumDirty)
            {
                _spectrumDirty = false;
                SpectrumUpdated?.Invoke(this, EventArgs.Empty);
            }
        };

        _recordingTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _recordingTimer.Tick += (_, _) => RefreshRecordingStatus();

        // Levels refresh twice a second, fast enough to watch while turning the gain.
        _levelTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _levelTimer.Tick += (_, _) => RefreshLevels();
        _levelTimer.Start();

        // Raised on the writer thread when the disk write fails (disk full, device removed).
        _recorder.RecordingFailed += (_, ex) => App.Current?.Dispatcher.InvokeAsync(async () =>
        {
            if (!IsRecording)
            {
                return;
            }

            await StopRecordingAsync();
            Status = $"Recording stopped: {ex.Message}";
        });
    }

    /// <summary>The decoders running on this radio, shown with their levels for adjusting the gain.</summary>
    public ObservableCollection<DecodeChannel> DecodeChannels => _decoders.Channels;

    /// <summary>The IQ level since the last refresh, with advice when it is too high or too low.</summary>
    [ObservableProperty]
    private string _levelStatus = "Start the radio to see its level.";

    /// <summary>True when the level needs the gain changed, so the line can stand out.</summary>
    [ObservableProperty]
    private bool _isLevelWarning;

    // Written by the pump, read by the half-second refresh. Only reset by the reader, so a lost
    // update just shows a slightly lower peak for one refresh.
    private float _peakMagnitude;
    private bool _peakSeen;

    // A smoothed spectrum, so each sonde's SNR doesn't jump with every FFT.
    private readonly float[] _levelSpectrum = new float[FftSize];
    private bool _levelSpectrumReady;

    private void RefreshLevels()
    {
        if (!IsStreaming)
        {
            LevelStatus = "Start the radio to see its level.";
            IsLevelWarning = false;
            SignalQuality = SignalQuality.Unknown;
            SignalQualityText = "Radio stopped";
            foreach (var channel in DecodeChannels)
            {
                channel.Signal = "-";
            }

            return;
        }

        if (_peakSeen)
        {
            var peak = Volatile.Read(ref _peakMagnitude);
            Volatile.Write(ref _peakMagnitude, 0f);
            _peakSeen = false;
            var dbfs = SignalMeter.ToDbfs(peak);
            _lastPeakDbfs = dbfs;
            LevelStatus = SignalMeter.DescribePeak(dbfs);
            IsLevelWarning = SignalMeter.NeedsGainChange(dbfs) && !AutoGain;
            SteerGain(dbfs);
        }

        if (!_levelSpectrumReady)
        {
            return;
        }

        var spectrum = (float[])_levelSpectrum.Clone();
        var center = SpectrumCenterHz;
        var rate = SpectrumSampleRate;
        RateSignal(SignalMeter.SignalToNoiseDb(spectrum, center, rate, TuningFrequencyMhz * 1e6));
        foreach (var channel in DecodeChannels)
        {
            channel.Signal = SignalMeter.SignalToNoiseDb(spectrum, center, rate, channel.FrequencyMhz * 1e6) is { } snr
                ? $"SNR {snr:F0} dB"
                : "outside window";
        }
    }

    /// <summary>Auto: moves the gain towards the best level, while a live radio's slider gain applies.</summary>
    private void SteerGain(double peakDbfs)
    {
        if (!AutoGain || !IsManualGain || IsReplaying || _device is null)
        {
            return;
        }

        var next = _autoGainControl.Next(peakDbfs, Gain, 0, MaxGain);
        if (next != Gain)
        {
            Gain = next;
            _logger.LogDebug("Auto gain: IQ peak {Peak:F0} dBFS, gain now {Gain:F0} dB", peakDbfs, next);
        }
    }

    private void RateSignal(double? snrDb)
    {
        SignalQuality = SignalQualityRating.Rate(_lastPeakDbfs, snrDb);
        SignalQualityText = SignalQuality switch
        {
            SignalQuality.Overload => AutoGain ? "Overload: Auto is lowering the gain" : "Overload: lower the gain",
            SignalQuality.Unknown => "Tune is outside the window",
            _ => $"{SignalQuality} (SNR {snrDb:F0} dB at {TuningFrequencyMhz:F3} MHz)",
        };
    }

    /// <summary>Raised on the UI thread when a new spectrum frame is ready to draw.</summary>
    public event EventHandler? SpectrumUpdated;

    private double _spectrumCenterHz;
    private double _spectrumSampleRate;

    /// <summary>Tuned frequency of the latest spectrum frame; its middle bin.</summary>
    public double SpectrumCenterHz => Volatile.Read(ref _spectrumCenterHz);

    /// <summary>Sample rate of the latest spectrum frame; the span from first to last bin.</summary>
    public double SpectrumSampleRate => Volatile.Read(ref _spectrumSampleRate);

    public ObservableCollection<RadioDeviceInfo> Devices { get; } = [];

    public ObservableCollection<string> Antennas { get; } = [];

    /// <summary>Signals found by the last scan of the tuned window.</summary>
    public ObservableCollection<CarrierCandidate> Candidates { get; } = [];

    public double[] SpectrumDb { get; }

    public double[,] Waterfall { get; }

    public IReadOnlyList<double> SampleRateOptions => _sampleRateOptions;

    public double MinFrequencyMhz { get; private set; } = 0.001;

    public double MaxFrequencyMhz { get; private set; } = 2000;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyPropertyChangedFor(nameof(CanUseBiasTee), nameof(BiasTeeToolTip), nameof(ShowSdrconnectChoice))]
    private RadioDeviceInfo? _selectedDevice;

    /// <summary>
    /// Receive an SDRplay through SDRconnect's engine instead of the SDRplay API service, as
    /// HackRFTools does. Applies at the next Start.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseBiasTee), nameof(BiasTeeToolTip))]
    private bool _useSdrconnect = true;

    /// <summary>An SDRplay is chosen and SDRconnect is installed, so the engine can be picked.</summary>
    public bool ShowSdrconnectChoice =>
        SdrplayOptions.SdrconnectInstalled && SdrplayService.IsSdrplayDriver(SelectedDevice?.Driver);

    partial void OnUseSdrconnectChanged(bool value) => _sdrplay.UseSdrconnect = value;

    private bool ThroughSdrconnect =>
        SdrplayService.IsSdrplayDriver(SelectedDevice?.Driver) && _sdrplay.UsesSdrconnect;

    /// <summary>True while looking for radios, which can take a few seconds.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private bool _isSearchingDevices;

    /// <summary>The chosen radio has a bias-T that StratoTrace knows how to switch.</summary>
    public bool CanUseBiasTee =>
        SelectedDevice is null || (DriverSettings.BiasTeeKeyFor(SelectedDevice.Driver) is not null && !ThroughSdrconnect);

    public string BiasTeeToolTip => CanUseBiasTee
        ? "Powers a preamplifier at the antenna through the cable. Only use it with equipment that needs it."
        : ThroughSdrconnect
        ? "Not available through SDRconnect: its WebSocket API has no bias-T control. Untick Use SDRconnect to use it."
        : $"Not available: StratoTrace can't switch a bias-T on this radio ({SelectedDevice?.Driver}). " +
          "Some radios, such as the Airspy HF+, have none.";

    [ObservableProperty]
    private string? _selectedAntenna;

    [ObservableProperty]
    private double _frequencyMhz = 403.0;

    [ObservableProperty]
    private double _sampleRate = 2.048e6;

    [ObservableProperty]
    private double _gain = 30;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsManualGain), nameof(IsGainSliderEnabled))]
    private bool _automaticGain = true;

    /// <summary>False for radios without AGC (HackRF); the gain slider then always applies.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsManualGain), nameof(IsGainSliderEnabled))]
    private bool _canUseAutomaticGain = true;

    /// <summary>
    /// StratoTrace sets the gain itself while the radio runs, from the IQ peak: as much as the
    /// converter takes without clipping. Unlike AGC, the radio's own control, it works on every radio.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGainSliderEnabled))]
    private bool _autoGain;

    /// <summary>The gain slider can be moved: the slider gain applies and Auto isn't setting it.</summary>
    public bool IsGainSliderEnabled => IsManualGain && !AutoGain;

    private readonly AutoGain _autoGainControl = new();

    /// <summary>How usable the signal at the tuning frequency is, for the coloured indicator.</summary>
    [ObservableProperty]
    private SignalQuality _signalQuality;

    [ObservableProperty]
    private string _signalQualityText = "Radio stopped";

    // The IQ peak from the last refresh, for rating the signal once the spectrum is in.
    private double _lastPeakDbfs = -180;

    [ObservableProperty]
    private double _maxGain = 60;

    /// <summary>The slider gain is what the radio uses: AGC is off, or the radio has none.</summary>
    public bool IsManualGain => !AutomaticGain || !CanUseAutomaticGain;

    /// <summary>How far to park the tuning frequency from the centre, clear of the DC spike, as a share of the sample rate.</summary>
    private const double DcAvoidanceFraction = 0.2;

    /// <summary>Closer to the centre than this, a signal shares the DC spike, so the radio is recentred.</summary>
    private const double DcGuardHz = 30_000;

    /// <summary>The tuning frequency may sit this share of the sample rate either side of the centre before the radio is recentred.</summary>
    private const double UsableWindowFraction = 0.4;

    /// <summary>Listen, volume and mute, shared with the Decode tab.</summary>
    public ListenViewModel Listen { get; }

    /// <summary>
    /// The frequency of interest: marked on the spectrum, played by Listen and used by the Decode
    /// tab. Set here, by clicking the spectrum or waterfall, or with the mouse wheel over them.
    /// </summary>
    [ObservableProperty]
    private double _tuningFrequencyMhz;

    /// <summary>Mouse-wheel step, and what a click on the spectrum snaps to, in kHz.</summary>
    [ObservableProperty]
    private double _tuningStepKhz = 10;

    public IReadOnlyList<double> TuningSteps { get; } = [1, 5, 10, 25, 100];

    private bool _followingTuning;

    partial void OnTuningFrequencyMhzChanged(double value)
    {
        if (!_followingTuning)
        {
            _tuning.SetTuning(value);
        }
    }

    /// <summary>Tunes to <paramref name="hertz"/>, snapped to the step: a click on the spectrum or waterfall.</summary>
    public void TuneTo(double hertz)
    {
        var step = TuningStepKhz * 1e3;
        TuningFrequencyMhz = Math.Round(hertz / step) * step / 1e6;
    }

    /// <summary>Moves the tuning frequency by whole steps: the mouse wheel.</summary>
    public void StepTuning(int steps)
    {
        var step = TuningStepKhz * 1e3;
        TuneTo((Math.Round(TuningFrequencyMhz * 1e6 / step) + steps) * step);
    }

    /// <summary>Moves the radio's centre by whole steps: the arrows, wheel and keys on the Centre box.</summary>
    public void StepCentre(int steps)
    {
        var step = TuningStepKhz * 1e3;
        CentreAt((Math.Round(FrequencyMhz * 1e6 / step) + steps) * step);
    }

    /// <summary>Moves the radio's centre to <paramref name="hertz"/>, snapped to the step: a right-click on the spectrum.</summary>
    public void CentreAt(double hertz)
    {
        if (RetuneBlockedReason is { } blocked)
        {
            Status = blocked;
            return;
        }

        var step = TuningStepKhz * 1e3;
        FrequencyMhz = Math.Round(hertz / step) * step / 1e6;
    }

    private void OnTuningChanged(double mhz)
    {
        _followingTuning = true;
        try
        {
            TuningFrequencyMhz = mhz;
        }
        finally
        {
            _followingTuning = false;
        }

        if (!_applyingSettings && !_followingCentre)
        {
            KeepTuningInView(mhz);
        }
    }

    /// <summary>
    /// Leaves the radio alone while the tuning frequency is in its window and clear of the DC
    /// spike; otherwise moves the centre below it, so the signal sits off to one side. Decoders
    /// extract their channels at an offset, so they keep running across the move.
    /// </summary>
    private void KeepTuningInView(double tuningMhz)
    {
        if (_device is null)
        {
            // Not started: centre for it now, and again once the radio's real rate is known.
            _tuningToSonde = true;
            try
            {
                FrequencyMhz = CenterFor(tuningMhz);
            }
            finally
            {
                _tuningToSonde = false;
            }

            _pendingSondeMhz = tuningMhz;
            return;
        }

        var offsetHz = (tuningMhz * 1e6) - _device.CenterFrequency;
        if (Math.Abs(offsetHz) >= DcGuardHz && Math.Abs(offsetHz) <= _device.SampleRate * UsableWindowFraction)
        {
            return;
        }

        if (RetuneBlockedReason is { } blocked)
        {
            Status = $"{tuningMhz:F4} MHz is {(Math.Abs(offsetHz) < DcGuardHz ? "on the DC spike" : "outside the window")}, " +
                     $"and the radio can't move: {blocked}";
            return;
        }

        _tuningToSonde = true;
        try
        {
            FrequencyMhz = CenterFor(tuningMhz);
        }
        finally
        {
            _tuningToSonde = false;
        }
    }

    /// <summary>Upper bound on that offset, so a wide sample rate does not push the sonde towards the filter edge.</summary>
    private const double MaxDcAvoidanceHz = 250_000;

    [ObservableProperty]
    private double _frequencyCorrectionPpm;

    [ObservableProperty]
    private bool _biasTee;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(
        nameof(StartCommand),
        nameof(StopCommand),
        nameof(StartRecordingCommand),
        nameof(ScanCommand),
        nameof(ScanBandCommand),
        nameof(RefreshDevicesCommand),
        nameof(DecodeCandidateCommand),
        nameof(DecodeAllCandidatesCommand))]
    private bool _isStreaming;

    /// <summary>The radio's stream died and the app is waiting to open it again.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    private bool _isReconnecting;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartRecordingCommand), nameof(StopRecordingCommand), nameof(ScanBandCommand))]
    [NotifyPropertyChangedFor(nameof(CanRetune), nameof(RetuneBlockedReason))]
    private bool _isRecording;

    /// <summary>True while a recording or the simulator is the source rather than a radio.</summary>
    [ObservableProperty]
    private bool _isReplaying;

    /// <summary>True while a recording is replayed: it holds one fixed window, so it can't be retuned.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanBandCommand))]
    [NotifyPropertyChangedFor(nameof(CanRetune), nameof(RetuneBlockedReason))]
    private bool _isPlayingRecording;

    /// <summary>
    /// The frequency can be changed: not while recording (the file holds one centre frequency),
    /// sweeping (the sweep owns the tuning) or replaying (a recording can't be retuned).
    /// </summary>
    public bool CanRetune => !IsRecording && !IsScanningBand && !IsPlayingRecording;

    /// <summary>Why the frequency can't be changed now, for the status line and tooltip.</summary>
    public string? RetuneBlockedReason =>
        IsRecording ? "Stop recording before retuning: a recording holds one centre frequency."
        : IsScanningBand ? "Wait for the band sweep to finish, or cancel it, before retuning."
        : IsPlayingRecording ? "A recording can't be retuned: it holds only the window it was recorded with."
        : null;

    [ObservableProperty]
    private string _recordingStatus = "Not recording";

    [ObservableProperty]
    private string _captureDirectory = IqRecorder.DefaultDirectory;

    [ObservableProperty]
    private string _captureNote = string.Empty;

    [ObservableProperty]
    private string _status = "Idle";

    [ObservableProperty]
    private double _bandStartMhz = 400.0;

    [ObservableProperty]
    private double _bandEndMhz = 406.0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanBandCommand), nameof(CancelScanCommand), nameof(ScanCommand))]
    [NotifyPropertyChangedFor(nameof(CanRetune), nameof(RetuneBlockedReason))]
    private bool _isScanningBand;

    [ObservableProperty]
    private double _scanProgress;

    /// <summary>Scan the tuned window in the background for sondes that start transmitting.</summary>
    [ObservableProperty]
    private bool _watchForNewSondes;

    /// <summary>Start a decoder for each new sonde the watch finds, rather than only listing it.</summary>
    [ObservableProperty]
    private bool _decodeNewSondesAutomatically;

    /// <summary>What the watch last did, shown under its switches.</summary>
    [ObservableProperty]
    private string _watchStatus = "Not watching.";

    [ObservableProperty]
    private string _hardwareDescription = string.Empty;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task RefreshDevicesAsync()
    {
        // Keep the radio picked this session, not only the one saved at startup.
        var current = SelectedDevice?.DeviceString ?? _preferredDeviceString;

        if (_session.BackendProblem is { } problem)
        {
            Devices.Clear();
            _logger.LogWarning("No radio backend available: {Reason}", problem);
            Status = "SoapySDR was not found, so no radio can be opened. Install PothosSDR (it includes " +
                     "SoapySDR), or set STRATOTRACE_SOAPY_DIR to the folder holding SoapySDR.dll. " +
                     "Replay and Simulate work without it.";
            return;
        }

        IsSearchingDevices = true;
        Status = "Looking for radios...";
        try
        {
            // Drivers can take seconds to probe USB devices; keep the window responsive meanwhile.
            var found = await Task.Run(_session.Enumerate);

            Devices.Clear();
            foreach (var device in found)
            {
                Devices.Add(device);
            }

            SelectedDevice = Devices.FirstOrDefault(d => d.DeviceString == current)
                ?? Devices.FirstOrDefault();

            // A stopped SDRplay service hides SDRplay radios without any error from SoapySDR.
            var sdrplayProblem = SdrplayService.Problem(SdrplayService.Query());
            if (sdrplayProblem is not null)
            {
                _logger.LogWarning("SDRplay API service is not running");
            }

            var foundText = Devices.Count switch
            {
                0 => "No SDR detected. Check the radio is plugged in and its SoapySDR driver module is installed.",
                1 => $"Found {Devices[0].Label}",
                _ => $"Found {Devices.Count} devices",
            };
            Status = sdrplayProblem is null ? foundText
                : Devices.Count == 0 ? sdrplayProblem
                : $"{foundText}. {sdrplayProblem}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Device enumeration failed");
            Status = $"Looking for radios failed: {ex.Message}";
        }
        finally
        {
            IsSearchingDevices = false;
        }
    }

    private bool CanStart() => !IsStreaming;

    private bool CanStartRadio() =>
        SelectedDevice is not null && !IsStreaming && !IsSearchingDevices && !IsReconnecting;

    [RelayCommand(CanExecute = nameof(CanStartRadio))]
    private async Task StartAsync()
    {
        if (SelectedDevice is not { } selected)
        {
            return;
        }

        RestoreLiveSettings();

        try
        {
            Status = $"Opening {selected.Label}...";
            _startNotes.Clear();

            // Subscribe before the session starts so no blocks are missed.
            _spectrumFeed = _session.Subscribe();

            // Opening a radio probes it over USB, which can take seconds: do it off the UI thread.
            // The capabilities update bound collections, so they are applied back on it.
            _device = await Task.Run(() => _session.StartAsync(selected, device =>
                App.Current.Dispatcher.Invoke(() =>
                {
                    ApplyCapabilities(device);
                    ApplySettings(device);
                })));

            StartPump(_spectrumFeed);
            IsStreaming = true;
            Status = $"Streaming {_device.SampleRate / 1e6:0.###} MS/s at {_device.CenterFrequency / 1e6:F4} MHz" +
                     string.Concat(_startNotes.Select(note => ". " + note));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start streaming");
            await StopStreamingAsync();
            Status = $"Start failed: {SdrplayService.ProblemFor(selected.Driver) ?? ex.Message}";
        }
    }

    private bool CanStop() => IsStreaming || IsReconnecting;

    private bool CanDecode() => IsStreaming;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync()
    {
        // Stopping on purpose also gives up waiting for a radio that dropped out.
        CancelReconnect();
        await StopStreamingAsync();
    }

    private async Task StopStreamingAsync()
    {
        _renderTimer.Stop();

        // A scan still collecting spectra must not finish silently after the next start.
        _windowScan.Cancel();
        _watchScan.Cancel();
        _bandScanCts?.Cancel();

        if (IsRecording)
        {
            await StopRecordingAsync();
        }

        // Decoders read the radio's samples; with the radio stopped they would sit at "Decoding"
        // with nothing to decode.
        await _decoders.StopAllAsync();

        if (_pumpCts is not null)
        {
            await _pumpCts.CancelAsync();
        }

        if (_pumpTask is not null)
        {
            try
            {
                await _pumpTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _pumpCts?.Dispose();
        _pumpCts = null;
        _pumpTask = null;
        _device = null;

        if (_spectrumFeed is not null)
        {
            _session.Unsubscribe(_spectrumFeed);
            _spectrumFeed = null;
        }

        await _session.StopAsync();

        IsStreaming = false;
        _levelSpectrumReady = false;
        SignalMarkers = [];
        if (IsReplaying)
        {
            IsReplaying = false;
            IsPlayingRecording = false;
            HardwareDescription = string.Empty;
        }

        RestoreLiveSettings();
        Status = "Stopped";
    }

    /// <summary>Keeps the live radio's frequency and rate before a replay or simulation replaces them.</summary>
    private void RememberLiveSettings()
    {
        _liveFrequencyMhz ??= FrequencyMhz;
        _liveSampleRate ??= SampleRate;
    }

    private void RestoreLiveSettings()
    {
        if (_liveFrequencyMhz is { } frequency)
        {
            _liveFrequencyMhz = null;
            FrequencyMhz = frequency;
        }

        if (_liveSampleRate is { } rate)
        {
            _liveSampleRate = null;
            SampleRate = rate;
        }
    }

    private bool CanStartRecording() => IsStreaming && !IsRecording;

    [RelayCommand(CanExecute = nameof(CanStartRecording))]
    private void StartRecording()
    {
        if (_device is null)
        {
            return;
        }

        try
        {
            var path = Path.Combine(
                CaptureDirectory,
                IqRecorder.BuildFileName(_device.CenterFrequency, _device.SampleRate));

            _recorder.Device = _device.Info.Label;
            _recorder.Antenna = SelectedAntenna;
            _recorder.Note = string.IsNullOrWhiteSpace(CaptureNote) ? null : CaptureNote;

            // The recorder owns the subscription, so a failed start or a write error releases it.
            _recorder.Start(() => _session.Subscribe(capacity: 64), _session.Unsubscribe, path);

            IsRecording = true;
            _recordingTimer.Start();
            Status = $"Recording to {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start recording");
            Status = $"Recording failed: {ex.Message}";
            IsRecording = false;
        }
    }

    private bool CanStopRecording() => IsRecording;

    [RelayCommand(CanExecute = nameof(CanStopRecording))]
    private async Task StopRecordingAsync()
    {
        _recordingTimer.Stop();

        // The note is written when the recording ends, so one typed after Record is kept.
        _recorder.Note = string.IsNullOrWhiteSpace(CaptureNote) ? null : CaptureNote;
        var path = await _recorder.StopAsync();

        IsRecording = false;
        RefreshRecordingStatus();

        if (path is not null)
        {
            Status = $"Saved {Path.GetFileName(path)} ({_recorder.SampleCount:N0} samples)";
        }
    }

    /// <summary>
    /// Averages several spectra and looks for sonde carriers in the tuned window. Radiosondes are
    /// 2-FSK, so a matched tone pair identifies one far more reliably than a single peak.
    /// </summary>
    private bool CanScanWindow() => IsStreaming && !IsScanningBand;

    [RelayCommand(CanExecute = nameof(CanScanWindow))]
    private void Scan()
    {
        // About two seconds of spectra, enough to average through fading.
        _windowScan.Request();

        Candidates.Clear();
        Status = "Scanning the tuned window...";
    }

    [RelayCommand]
    private void TuneToCandidate(CarrierCandidate? candidate)
    {
        if (candidate is null)
        {
            return;
        }

        if (RetuneBlockedReason is { } blocked)
        {
            Status = blocked;
            return;
        }

        var sondeType = candidate.SondeType ?? SondeType.Rs41;
        _tuning.RequestTune(candidate.FrequencyHz / 1e6, sondeType);
        Status = $"Tuned to {sondeType} candidate at {candidate.FrequencyHz / 1e6:F4} MHz";
    }

    /// <summary>Decodes a candidate in place — no retuning, so other channels keep running.</summary>
    [RelayCommand(CanExecute = nameof(CanDecode))]
    private async Task DecodeCandidateAsync(CarrierCandidate? candidate)
    {
        if (candidate is null)
        {
            return;
        }

        var sondeType = await EnsureClassifiedAsync(candidate);
        if (sondeType is null)
        {
            Status = $"Could not identify the signal at {candidate.FrequencyHz / 1e6:F4} MHz: " +
                     $"{_decoders.LastFailure ?? "no sonde recognised"} You can choose a decoder on the Decode tab.";
            return;
        }

        var channel = await _decoders.StartChannelAsync(sondeType.Value, candidate.FrequencyHz / 1e6);
        Status = channel is not null
            ? channel.Warning ?? $"Decoding {sondeType.Value} at {candidate.FrequencyHz / 1e6:F4} MHz ({_decoders.Channels.Count} active)"
            : $"Could not decode {candidate.FrequencyHz / 1e6:F4} MHz as {sondeType.Value}: {_decoders.LastFailure ?? "unknown error"}";
    }

    private bool CanDecodeAll() => IsStreaming && Candidates.Count > 0;

    /// <summary>Starts a decoder for every candidate that fits in the tuned window.</summary>
    [RelayCommand(CanExecute = nameof(CanDecodeAll))]
    private async Task DecodeAllCandidatesAsync()
    {
        var started = 0;
        var identified = 0;
        string? firstFailure = null;

        // Signals already being decoded need no second look, and sonde-like ones go first in
        // case the channel limit is reached part way.
        var candidates = Candidates
            .Where(candidate => !_decoders.Channels.Any(channel =>
                Math.Abs((channel.FrequencyMhz * 1e6) - candidate.FrequencyHz) < 5_000))
            .OrderByDescending(candidate => candidate.IsFskPair)
            .ThenByDescending(candidate => candidate.SnrDb)
            .ToArray();

        if (candidates.Length == 0)
        {
            Status = $"Every signal found is already being decoded ({_decoders.Channels.Count} active).";
            return;
        }

        // One at a time: identifying a signal filters the whole stream and runs dft_detect, and
        // doing all of them at once starved the decoders already running.
        foreach (var candidate in candidates)
        {
            if (_decoders.Channels.Count >= _decoders.MaxChannels)
            {
                firstFailure ??= $"Channel limit reached ({_decoders.MaxChannels}).";
                break;
            }

            var sondeType = await EnsureClassifiedAsync(candidate);
            if (sondeType is null)
            {
                continue;
            }

            identified++;
            if (await _decoders.StartChannelAsync(sondeType.Value, candidate.FrequencyHz / 1e6) is not null)
            {
                started++;
            }
            else
            {
                firstFailure ??= _decoders.LastFailure;
            }
        }

        Status = started > 0
            ? $"Started {started} decoder(s); {_decoders.Channels.Count} active" +
              (firstFailure is null ? string.Empty : $". {firstFailure}")
            : identified == 0 && firstFailure is null
                ? $"None of the {candidates.Length} signal(s) was recognised as a sonde. Choose a decoder on the Decode tab to try one anyway."
                : $"No decoder could be started: {firstFailure ?? "unknown error"}";
    }

    /// <summary>
    /// Returns the candidate's sonde type, running dft_detect on it first when the scan could not
    /// say. The identified type is written back into <see cref="Candidates"/> so the list shows it.
    /// </summary>
    private async Task<SondeType?> EnsureClassifiedAsync(CarrierCandidate candidate)
    {
        if (candidate.SondeType is { } known && known != global::StratoTrace.Core.SondeType.Unknown)
        {
            return known;
        }

        Status = $"Identifying the signal at {candidate.FrequencyHz / 1e6:F4} MHz...";
        var type = await _decoders.ClassifyAsync(candidate.FrequencyHz / 1e6);
        if (type is null)
        {
            return null;
        }

        var index = Candidates.IndexOf(candidate);
        if (index >= 0)
        {
            Candidates[index] = candidate with { SondeType = type };
        }

        return type;
    }

    /// <summary>Finds the carriers in an averaged spectrum of the window, on the IQ thread.</summary>
    private List<CarrierCandidate>? DetectCarriers(float[] averaged, IqBlock block)
    {
        var device = _device;
        return device is null
            ? null
            : _detector.Detect(
                averaged, block.CenterFrequency, block.SampleRate,
                CarrierDetector.DcExclusionFor(device.Capabilities.SupportsDcOffsetCorrection)).ToList();
    }

    private void CompleteScan(float[] averaged, IqBlock block)
    {
        if (DetectCarriers(averaged, block) is not { } candidates)
        {
            return;
        }

        App.Current?.Dispatcher.InvokeAsync(() =>
        {
            Candidates.Clear();
            foreach (var candidate in candidates)
            {
                Candidates.Add(candidate);
            }

            var pairs = candidates.Count(candidate => candidate.IsFskPair);
            Status = candidates.Count == 0
                ? "Scan found no signals above the noise floor."
                : $"Scan found {candidates.Count} signal(s), {pairs} matching an FSK sonde pattern.";
        });
    }

    private void RequestWatchScan()
    {
        // A sweep owns the tuning, and a round still identifying signals has the stream busy.
        if (!WatchForNewSondes || !IsStreaming || IsScanningBand || _watch.IsBusy || _watchScan.IsActive)
        {
            return;
        }

        _watchScan.Request();
    }

    private void CompleteWatchScan(float[] averaged, IqBlock block)
    {
        if (DetectCarriers(averaged, block) is not { } candidates)
        {
            return;
        }

        App.Current?.Dispatcher.InvokeAsync(() => _watch.ConsiderAsync(candidates));
    }

    /// <summary>Lists a sonde the watch found but did not decode, so one click decodes it.</summary>
    private void OfferCandidate(CarrierCandidate candidate)
    {
        var existing = Candidates.FirstOrDefault(c => Math.Abs(c.FrequencyHz - candidate.FrequencyHz) < 5_000);
        if (existing is not null)
        {
            Candidates[Candidates.IndexOf(existing)] = candidate;
        }
        else
        {
            Candidates.Add(candidate);
        }
    }

    partial void OnWatchForNewSondesChanged(bool value)
    {
        _watch.IsEnabled = value;
        UpdateWatchTimer();
    }

    partial void OnDecodeNewSondesAutomaticallyChanged(bool value) => _watch.DecodeAutomatically = value;

    partial void OnIsStreamingChanged(bool value)
    {
        if (!value)
        {
            _watch.Reset();
        }

        UpdateWatchTimer();
    }

    private void UpdateWatchTimer()
    {
        if (WatchForNewSondes && IsStreaming)
        {
            if (!_watchTimer.IsEnabled)
            {
                _watchTimer.Start();
                WatchStatus = "Watching for sondes: first look in a few seconds.";

                // Look straight away rather than after a whole interval.
                RequestWatchScan();
            }
        }
        else
        {
            _watchTimer.Stop();
            _watchScan.Cancel();
            WatchStatus = WatchForNewSondes ? "Watching starts when the radio does." : "Not watching.";
        }
    }

    private bool CanScanBand() =>
        IsStreaming && !IsScanningBand && !IsRecording && !IsPlayingRecording && !_decoders.IsDecoding;

    /// <summary>
    /// Sweeps the whole band by retuning across it. Reception is interrupted while this runs, so
    /// any active decode should be stopped first.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanScanBand))]
    private async Task ScanBandAsync()
    {
        if (BandEndMhz <= BandStartMhz)
        {
            Status = $"The band end ({BandEndMhz:F3} MHz) must be above its start ({BandStartMhz:F3} MHz).";
            return;
        }

        _windowScan.Cancel();
        _watchScan.Cancel();
        _bandScanCts = new CancellationTokenSource();
        IsScanningBand = true;
        ScanProgress = 0;
        Candidates.Clear();

        try
        {
            var progress = new Progress<BandScanProgress>(report =>
            {
                ScanProgress = report.PercentComplete;
                Status =
                    $"Scanning {report.CurrentFrequencyHz / 1e6:F3} MHz " +
                    $"({report.SegmentIndex}/{report.SegmentCount}), {report.CandidatesSoFar} hit(s)";
            });

            var results = await _bandScan.ScanAsync(
                _session,
                new BandScanOptions { StartHz = BandStartMhz * 1e6, EndHz = BandEndMhz * 1e6 },
                progress,
                _bandScanCts.Token);

            foreach (var candidate in results)
            {
                Candidates.Add(candidate);
            }

            var pairs = results.Count(candidate => candidate.IsFskPair);
            Status = results.Count == 0
                ? $"Swept {BandStartMhz:F1}-{BandEndMhz:F1} MHz, nothing found."
                : $"Swept {BandStartMhz:F1}-{BandEndMhz:F1} MHz: {results.Count} signal(s), {pairs} FSK pair(s).";
        }
        catch (OperationCanceledException)
        {
            Status = "Band scan cancelled.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Band scan failed");
            Status = $"Band scan failed: {ex.Message}";
        }
        finally
        {
            _bandScanCts?.Dispose();
            _bandScanCts = null;
            IsScanningBand = false;
            ScanProgress = 0;
        }
    }

    [RelayCommand(CanExecute = nameof(IsScanningBand))]
    private void CancelScan() => _bandScanCts?.Cancel();

    [RelayCommand]
    private void OpenCaptureFolder()
    {
        Directory.CreateDirectory(CaptureDirectory);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = CaptureDirectory,
            UseShellExecute = true,
        });
    }

    /// <summary>"All types" first, then each type the simulator can show on its own.</summary>
    public IReadOnlyList<SimulationChoice> SimulationChoices { get; } =
    [
        new("All types", SondeSignalProfile.All, "One sonde of every type, side by side across the window"),
        .. SondeSignalProfile.All.Select(profile => new SimulationChoice(profile.Name, [profile], profile.Description)),
    ];

    [ObservableProperty]
    private SimulationChoice? _selectedSimulation;

    /// <summary>Named signals to label on the spectrum: the simulated sondes, while simulating.</summary>
    [ObservableProperty]
    private IReadOnlyList<SignalMarker> _signalMarkers = [];

    /// <summary>
    /// Runs the session from simulated sondes in receiver noise, to show what each type's signal
    /// looks like on the spectrum and waterfall. Nothing decoded from it is saved or uploaded.
    /// </summary>
    [RelayCommand]
    private async Task SimulateAsync()
    {
        var choice = SelectedSimulation ?? SimulationChoices[0];
        try
        {
            await StopAsync();
            RememberLiveSettings();

            // Keep to a rate a real receiver would use; very high rates cost CPU to synthesise.
            var rate = SampleRate is >= 250_000 and <= 2_500_000 ? SampleRate : 1_000_000;

            _spectrumFeed = _session.Subscribe();
            var simulator = await _session.StartSimulationAsync(choice.Profiles, FrequencyMhz * 1e6, rate);
            _device = simulator;
            IsReplaying = true;

            SampleRate = simulator.SampleRate;
            HardwareDescription =
                $"Simulator  |  {simulator.SampleRate / 1e3:N0} kS/s  |  " +
                string.Join(", ", simulator.Transmitters.Select(t => $"{t.Profile.Name} {t.FrequencyHz / 1e6:F2}"));

            SignalMarkers = [.. simulator.Transmitters.Select(t => new SignalMarker(t.FrequencyHz, t.Profile.Name))];
            StartPump(_spectrumFeed);
            IsStreaming = true;
            Status = choice.Profiles.Count == 1
                ? $"Simulating {choice.Name} at {simulator.Transmitters[0].FrequencyHz / 1e6:F3} MHz: {choice.Description}"
                : $"Simulating {choice.Profiles.Count} sonde types; hover over a signal for its frequency";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start the simulator");
            await StopAsync();
            Status = $"Simulator failed: {ex.Message}";
        }
    }

    /// <summary>Runs the session from a recorded capture, so the whole app works with no hardware.</summary>
    [RelayCommand]
    private async Task ReplayCaptureAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Replay IQ capture",
            Filter = "IQ captures (*.wav;*.cf32)|*.wav;*.cf32|WAV IQ (*.wav)|*.wav|Raw CF32 (*.cf32)|*.cf32",
            InitialDirectory = Directory.Exists(CaptureDirectory) ? CaptureDirectory : null,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        await ReplayPathAsync(dialog.FileName);
    }

    [RelayCommand]
    private async Task OpenIqWaveAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open IQ Wave file",
            Filter = "IQ Wave files (*.wav)|*.wav",
            InitialDirectory = Directory.Exists(CaptureDirectory) ? CaptureDirectory : null,
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() == true)
        {
            await ReplayPathAsync(dialog.FileName);
        }
    }

    private async Task ReplayPathAsync(string path)
    {
        try
        {
            await StopAsync();
            RememberLiveSettings();

            _spectrumFeed = _session.Subscribe();
            _device = await _session.StartReplayAsync(path);
            IsReplaying = true;
            IsPlayingRecording = true;

            FrequencyMhz = _device.CenterFrequency / 1e6;
            SampleRate = _device.SampleRate;
            HardwareDescription =
                $"Replay: {Path.GetFileName(path)}  |  " +
                $"{_device.SampleRate / 1e3:N0} kS/s  |  centre {_device.CenterFrequency / 1e6:F4} MHz";

            StartPump(_spectrumFeed);
            IsStreaming = true;
            Status = $"Replaying {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to replay capture");
            await StopAsync();
            Status = $"Replay failed: {ex.Message}";
        }
    }

    /// <summary>Restores the saved radio settings. Called once at startup, before any device opens.</summary>
    public void ApplySettings(AppSettings settings)
    {
        _preferredDeviceString = settings.DeviceString;
        SelectedAntenna = settings.Antenna ?? SelectedAntenna;
        TuningStepKhz = settings.TuningStepKhz is { } step && TuningSteps.Contains(step) ? step : TuningStepKhz;

        // Keep the saved centre and tuning frequency as saved: neither moves the other here.
        _applyingSettings = true;
        try
        {
            FrequencyMhz = settings.FrequencyMhz ?? FrequencyMhz;
            _tuning.SetTuning(settings.TuningFrequencyMhz ?? settings.DecodeFrequencyMhz ?? FrequencyMhz);
        }
        finally
        {
            _applyingSettings = false;
        }

        foreach (var (device, antennas) in settings.KnownAntennas ?? [])
        {
            _knownAntennas[device] = antennas;
        }

        if (settings.SampleRates is { Length: > 0 } known && settings.SampleRatesDevice is { } knownDevice)
        {
            _knownSampleRates = known;
            _knownSampleRatesDevice = knownDevice;
        }

        // The radio's own list arrives when it opens; until then offer the rates it had last
        // time, or a typical set, so a rate can be chosen before Start.
        SetSampleRateOptions(
            _knownSampleRatesDevice == _preferredDeviceString && _knownSampleRates is { } rates
                ? rates
                : DefaultSampleRates,
            settings.SampleRate is { } rate && rate > 0 ? rate : SampleRate);

        Gain = settings.Gain ?? Gain;
        AutomaticGain = settings.AutomaticGain ?? AutomaticGain;
        AutoGain = settings.AutoGain ?? AutoGain;
        FrequencyCorrectionPpm = settings.FrequencyCorrectionPpm ?? FrequencyCorrectionPpm;
        BiasTee = settings.BiasTee ?? BiasTee;
        UseSdrconnect = settings.UseSdrconnect ?? UseSdrconnect;
        CaptureDirectory = string.IsNullOrWhiteSpace(settings.CaptureDirectory)
            ? CaptureDirectory
            : settings.CaptureDirectory;
        BandStartMhz = settings.BandStartMhz ?? BandStartMhz;
        BandEndMhz = settings.BandEndMhz ?? BandEndMhz;
        WatchForNewSondes = settings.WatchForNewSondes ?? WatchForNewSondes;
        DecodeNewSondesAutomatically = settings.DecodeNewSondesAutomatically ?? DecodeNewSondesAutomatically;
    }

    public AppSettings CaptureSettings(AppSettings settings) => settings with
    {
        DeviceString = SelectedDevice?.DeviceString ?? _preferredDeviceString,
        Antenna = SelectedAntenna,
        FrequencyMhz = _liveFrequencyMhz ?? FrequencyMhz,
        TuningFrequencyMhz = TuningFrequencyMhz,
        TuningStepKhz = TuningStepKhz,
        SampleRate = _liveSampleRate ?? SampleRate,
        Gain = Gain,
        AutomaticGain = AutomaticGain,
        AutoGain = AutoGain,
        FrequencyCorrectionPpm = FrequencyCorrectionPpm,
        BiasTee = BiasTee,
        UseSdrconnect = UseSdrconnect,
        CaptureDirectory = CaptureDirectory,
        BandStartMhz = BandStartMhz,
        BandEndMhz = BandEndMhz,
        WatchForNewSondes = WatchForNewSondes,
        DecodeNewSondesAutomatically = DecodeNewSondesAutomatically,
        SampleRates = _knownSampleRates,
        SampleRatesDevice = _knownSampleRatesDevice,
        KnownAntennas = _knownAntennas.Count > 0
            ? _knownAntennas.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray())
            : null,
    };

    /// <summary>Offers <paramref name="rates"/>, keeping <paramref name="wanted"/> on the list.</summary>
    private void SetSampleRateOptions(IReadOnlyCollection<double> rates, double wanted)
    {
        _sampleRateOptions = [.. rates.Append(wanted).Where(rate => rate > 0).Distinct().Order()];
        OnPropertyChanged(nameof(SampleRateOptions));
        SampleRate = wanted;
    }

    partial void OnSelectedDeviceChanged(RadioDeviceInfo? value)
    {
        if (value is null || IsStreaming)
        {
            return;
        }

        // Offer its antennas now: from when it was last opened (what it really has), or from the
        // device list for a radio not opened yet.
        ShowAntennas(
            _knownAntennas.GetValueOrDefault(value.DeviceString) is { Count: > 0 } known ? known : value.Antennas,
            keepWhenEmpty: true);

        // A different radio offers different rates: show the ones it had last time if known.
        SetSampleRateOptions(
            value.DeviceString == _knownSampleRatesDevice && _knownSampleRates is { } rates
                ? rates
                : DefaultSampleRates,
            SampleRate);
    }

    /// <summary>
    /// Fills the Antenna list, keeping the chosen antenna when the list has it. Otherwise the first
    /// is chosen; with an empty list, the choice is kept for when the radio is open
    /// (<paramref name="keepWhenEmpty"/>) or cleared.
    /// </summary>
    private void ShowAntennas(IReadOnlyList<string> antennas, bool keepWhenEmpty)
    {
        // Read it first: clearing the list can clear the combo box's selection, and with it this.
        var previous = SelectedAntenna;
        Antennas.Clear();
        foreach (var antenna in antennas)
        {
            Antennas.Add(antenna);
        }

        SelectedAntenna = previous is not null && Antennas.Contains(previous)
            ? previous
            : Antennas.FirstOrDefault() ?? (keepWhenEmpty ? previous : null);
    }

    private void RefreshRecordingStatus() =>
        RecordingStatus = IsRecording
            ? $"Recording {_recorder.Duration:hh\\:mm\\:ss}  |  {_recorder.BytesWritten / 1024d / 1024d:F1} MB"
            : "Not recording";

    partial void OnFrequencyMhzChanged(double value)
    {
        if (!_tuningToSonde)
        {
            _pendingSondeMhz = null;
        }

        var device = _device;
        if (device is null || IsPlayingRecording)
        {
            KeepTuningWithCentre(value);
            return;
        }

        var range = device.Capabilities.FrequencyRange;
        var clamped = range.Clamp(value * 1e6) / 1e6;
        if (Math.Abs(clamped - value) > 1e-9)
        {
            // Show the frequency actually tuned, not the one typed, and say why.
            FrequencyMhz = clamped;
            Status = $"{value:F4} MHz is outside this radio's range ({range.Minimum / 1e6:F3}-" +
                     $"{range.Maximum / 1e6:F3} MHz); tuned to {clamped:F4} MHz.";
            return;
        }

        Apply(d => d.SetCenterFrequency(value * 1e6));
        KeepTuningWithCentre(value);
    }

    /// <summary>
    /// The centre was moved by hand (typed, or a recording's): if the tuning frequency is no longer
    /// in the window, or is now on the DC spike, it moves to just above the new centre. Otherwise
    /// the next tuning step would move the radio back to where the old tuning frequency was.
    /// </summary>
    private void KeepTuningWithCentre(double centerMhz)
    {
        if (_tuningToSonde || _applyingSettings)
        {
            return;
        }

        var rate = _device?.SampleRate ?? SampleRate;
        var offsetHz = (TuningFrequencyMhz - centerMhz) * 1e6;
        if (Math.Abs(offsetHz) >= DcGuardHz && Math.Abs(offsetHz) <= rate * UsableWindowFraction)
        {
            return;
        }

        var step = TuningStepKhz * 1e3;
        var tuneHz = (centerMhz * 1e6) + Math.Min(rate * DcAvoidanceFraction, MaxDcAvoidanceHz);

        // Placed clear of the spike in the new window already: the centre must not move for it.
        _followingCentre = true;
        try
        {
            _tuning.SetTuning(Math.Round(tuneHz / step) * step / 1e6);
        }
        finally
        {
            _followingCentre = false;
        }
    }

    private bool _followingCentre;

    partial void OnGainChanged(double value)
    {
        if (IsManualGain)
        {
            Apply(device => device.SetGain(value));
        }
    }

    partial void OnAutoGainChanged(bool value)
    {
        _autoGainControl.Reset();
        if (value)
        {
            // The radio's AGC would fight it.
            AutomaticGain = false;
        }
    }

    partial void OnAutomaticGainChanged(bool value)
    {
        if (value && CanUseAutomaticGain)
        {
            AutoGain = false;
        }

        ApplyAutomaticGain(value);
    }

    private void ApplyAutomaticGain(bool value) => Apply(device =>
    {
        if (device.Capabilities.SupportsAutomaticGain)
        {
            device.SetAutomaticGain(value);
        }

        if (UsesManualGain(device, value))
        {
            device.SetGain(Gain);
        }
    });

    /// <summary>
    /// A radio without AGC must be given a gain even when the AGC box is ticked; otherwise it sits
    /// at the driver's power-on default, which on a HackRF is far too low to hear a sonde.
    /// </summary>
    private static bool UsesManualGain(IRadioDevice device, bool automaticGain) =>
        !automaticGain || !device.Capabilities.SupportsAutomaticGain;

    /// <summary>
    /// The radio centre to use for a sonde at <paramref name="sondeMhz"/>. Radios that correct
    /// their DC offset are centred on it; others are tuned below it so the sonde sits clear of the
    /// DC spike. Decoders extract the channel at its offset, so either way works.
    /// </summary>
    private double CenterFor(double sondeMhz)
    {
        var rate = _device?.SampleRate ?? SampleRate;
        var offsetHz = Math.Min(rate * DcAvoidanceFraction, MaxDcAvoidanceHz);
        return sondeMhz - offsetHz / 1e6;
    }

    partial void OnFrequencyCorrectionPpmChanged(double value) =>
        Apply(device => device.SetFrequencyCorrection(value));

    partial void OnSelectedAntennaChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            Apply(device => device.SetAntenna(value));
        }
    }

    partial void OnBiasTeeChanged(bool value) => Apply(device =>
    {
        if (ApplyBiasTee(device, value) is { } problem)
        {
            Status = problem;
        }
    });

    /// <summary>Switches the bias-T; returns why it could not be, or null when it was.</summary>
    private static string? ApplyBiasTee(IRadioDevice device, bool value)
    {
        if (DriverSettings.BiasTeeKeyFor(device.Info.Driver) is not { } key)
        {
            return value
                ? $"Bias-T is not available on this radio ({device.Info.Driver}), so it stays off."
                : null;
        }

        var wanted = value ? "true" : "false";
        string? actual;
        try
        {
            device.WriteDriverSetting(key, wanted);

            // Drivers ignore settings they don't know without an error, so check it took.
            actual = device.ReadDriverSetting(key);
        }
        catch (SoapyException ex)
        {
            return $"Could not switch the bias-T: {ex.Message}";
        }

        return string.IsNullOrEmpty(actual) || string.Equals(actual, wanted, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"The radio did not accept the bias-T setting (it reports {actual}); this model may not have one.";
    }

    private void ApplyCapabilities(IRadioDevice device)
    {
        var capabilities = device.Capabilities;

        HardwareDescription =
            $"{capabilities.HardwareKey}  |  {capabilities.FrequencyRange.Minimum / 1e6:F3}-" +
            $"{capabilities.FrequencyRange.Maximum / 1e6:F0} MHz  |  gain stages: " +
            $"{string.Join(", ", capabilities.GainElements.Select(element => element.Name))}";

        CanUseAutomaticGain = capabilities.SupportsAutomaticGain;
        if (capabilities.OverallGainRange.Maximum > 0)
        {
            MaxGain = capabilities.OverallGainRange.Maximum;
        }

        MinFrequencyMhz = capabilities.FrequencyRange.Minimum / 1e6;
        MaxFrequencyMhz = capabilities.FrequencyRange.Maximum / 1e6;
        OnPropertyChanged(nameof(MinFrequencyMhz));
        OnPropertyChanged(nameof(MaxFrequencyMhz));

        _knownAntennas[device.Info.DeviceString] = capabilities.Antennas;
        ShowAntennas(capabilities.Antennas, keepWhenEmpty: false);

        var lowest = Math.Max(250_000, capabilities.MinimumUsableSampleRate);
        double[] rates = capabilities.SampleRates.Count > 0
            ? [.. capabilities.SampleRates.Where(rate => rate >= lowest && rate <= 10_000_000).Distinct().Order()]
            : [2.048e6];

        if (rates.Length == 0)
        {
            rates = [capabilities.MaxSampleRate > 0 ? capabilities.MaxSampleRate : 2.048e6];
        }

        _sampleRateOptions = rates;
        OnPropertyChanged(nameof(SampleRateOptions));

        // Remember them, so they can be chosen before Start next time.
        _knownSampleRates = rates;
        _knownSampleRatesDevice = device.Info.DeviceString;

        if (!rates.Contains(SampleRate))
        {
            // A rate chosen before the radio was open, or one another radio had: use the nearest.
            var wanted = SampleRate;
            SampleRate = rates.MinBy(rate => Math.Abs(rate - wanted));
            _startNotes.Add($"This radio has no {wanted / 1e6:0.###} MS/s rate, so it uses {SampleRate / 1e6:0.###} MS/s");
        }
    }

    // Things worth saying once the radio has started, gathered while it is set up.
    private readonly List<string> _startNotes = [];

    private void ApplySettings(IRadioDevice device)
    {
        _autoGainControl.Reset();
        device.SetSampleRate(SampleRate);

        // Tune here or Tune to sonde used before Start, or a tuning frequency (saved, or from an
        // older version that had none) on the centre: now the radio is known, keep the signal off
        // its DC spike, as tuning does while the radio runs. A centre typed away from the tuning
        // frequency is left where it is.
        if (_pendingSondeMhz is null && Math.Abs(TuningFrequencyMhz - FrequencyMhz) * 1e6 < DcGuardHz)
        {
            _pendingSondeMhz = TuningFrequencyMhz;
        }

        if (_pendingSondeMhz is { } sondeMhz)
        {
            _pendingSondeMhz = null;
            var offsetHz = Math.Min(device.SampleRate * DcAvoidanceFraction, MaxDcAvoidanceHz);
            _tuningToSonde = true;
            try
            {
                FrequencyMhz = sondeMhz - offsetHz / 1e6;
            }
            finally
            {
                _tuningToSonde = false;
            }
        }

        var centerHz = device.Capabilities.FrequencyRange.Clamp(FrequencyMhz * 1e6);
        device.SetCenterFrequency(centerHz);
        FrequencyMhz = centerHz / 1e6;

        if (device.Capabilities.SupportsAutomaticGain)
        {
            device.SetAutomaticGain(AutomaticGain);
        }

        if (UsesManualGain(device, AutomaticGain))
        {
            device.SetGain(Gain);
        }

        if (FrequencyCorrectionPpm != 0)
        {
            device.SetFrequencyCorrection(FrequencyCorrectionPpm);
        }

        // _device is not set yet while the session configures the radio, so the change handlers
        // for these were no-ops: apply them here.
        if (!string.IsNullOrWhiteSpace(SelectedAntenna))
        {
            device.SetAntenna(SelectedAntenna);
        }

        if (ApplyBiasTee(device, BiasTee) is { } problem)
        {
            _startNotes.Add(problem);
        }
    }

    private void StartPump(ChannelReader<IqBlock> source)
    {
        var cts = new CancellationTokenSource();
        _pumpCts = cts;
        _pumpTask = Task.Run(() => PumpAsync(source, cts.Token));
        _renderTimer.Start();
    }

    private async Task PumpAsync(ChannelReader<IqBlock> source, CancellationToken cancellationToken)
    {
        string? endReason = null;

        try
        {
            await foreach (var block in source.ReadAllAsync(cancellationToken))
            {
                using (block)
                {
                    var peak = SignalMeter.PeakMagnitude(block.Span);
                    if (peak > Volatile.Read(ref _peakMagnitude))
                    {
                        Volatile.Write(ref _peakMagnitude, peak);
                    }

                    _peakSeen = true;

                    if (block.Length >= FftSize)
                    {
                        _analyzer.Process(block.Span[..FftSize], _spectrumScratch);
                        Volatile.Write(ref _spectrumCenterHz, block.CenterFrequency);
                        Volatile.Write(ref _spectrumSampleRate, block.SampleRate);
                        UpdateSpectrum();

                        if (_windowScan.Add(block, _spectrumScratch) is { } scanned)
                        {
                            CompleteScan(scanned, block);
                        }

                        if (_watchScan.Add(block, _spectrumScratch) is { } watched)
                        {
                            CompleteWatchScan(watched, block);
                        }
                    }
                }
            }

            // The feed ended without Stop: the device failed or a non-looping replay finished.
            endReason = "Stream ended";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Spectrum pump failed");
            endReason = $"Stream failed: {ex.Message}";
        }

        if (endReason is not null && !cancellationToken.IsCancellationRequested)
        {
            App.Current?.Dispatcher.InvokeAsync(async () =>
            {
                // Only tear down if this pump is still the current one.
                if (_pumpCts?.Token != cancellationToken)
                {
                    return;
                }

                _pumpTask = null;
                var driver = SelectedDevice?.Driver;

                // A live radio is opened again; a replay or the simulator that ended just stops.
                if (!_session.IsReplaying && SelectedDevice is not null)
                {
                    await ReconnectAsync(endReason);
                    return;
                }

                await StopAsync();
                Status = SdrplayService.ProblemFor(driver) is { } problem ? $"{endReason}. {problem}" : endReason;
            });
        }
    }

    /// <summary>
    /// The live radio's stream died (unplugged, a USB reset, a driver error). Rather than leave
    /// everything stopped until someone notices, keep trying to open the radio again, and once it
    /// is back restart the decoders that were running, on the same sondes.
    /// </summary>
    private async Task ReconnectAsync(string endReason)
    {
        var restore = _decoders.Channels
            .Select(channel => (channel.SondeType, channel.FrequencyMhz, Watched: _watch.Started(channel)))
            .ToList();
        var wasRecording = IsRecording;

        CancelReconnect();
        var cts = new CancellationTokenSource();
        _reconnectCts = cts;

        await StopStreamingAsync();
        IsReconnecting = true;

        _logger.LogWarning(
            "{Reason}: reopening the radio, then {Count} decoder(s)", endReason, restore.Count);
        _decoders.Report($"{endReason}. Trying to open the radio again; press Stop to give up.");

        // A radio that came back but died again at once (it opened, then gave no samples) carries
        // on the schedule where it left off, rather than retrying every couple of seconds forever.
        var firstAttempt = DateTimeOffset.UtcNow - _lastReconnectAt < TimeSpan.FromMinutes(1)
            ? _lastReconnectAttempt + 1
            : 1;

        var lastProblem = string.Empty;
        try
        {
            for (var attempt = firstAttempt; ; attempt++)
            {
                var delay = RadioReconnectSchedule.DelayBefore(attempt);
                Status = $"{endReason}{lastProblem}. Opening the radio again in {delay.TotalSeconds:0} s " +
                         $"(try {attempt}); Stop gives up.";

                await Task.Delay(delay, cts.Token);

                // While the radio opens, Stop is off as for any start: it can't interrupt one.
                IsReconnecting = false;
                await StartAsync();
                IsReconnecting = !IsStreaming;
                cts.Token.ThrowIfCancellationRequested();

                if (IsStreaming)
                {
                    _lastReconnectAt = DateTimeOffset.UtcNow;
                    _lastReconnectAttempt = attempt;
                    break;
                }

                lastProblem = Status.StartsWith("Start failed: ", StringComparison.Ordinal)
                    ? $"; still failing ({Status["Start failed: ".Length..].TrimEnd('.')})"
                    : string.Empty;
            }
        }
        catch (OperationCanceledException) when (cts.Token.IsCancellationRequested)
        {
            // Stop, another source, or the app closing: whoever cancelled has set things up.
            return;
        }
        finally
        {
            if (ReferenceEquals(_reconnectCts, cts))
            {
                _reconnectCts = null;
                IsReconnecting = false;
            }

            cts.Dispose();
        }

        var restarted = 0;
        foreach (var (type, mhz, watched) in restore)
        {
            if (await _decoders.StartChannelAsync(type, mhz) is not { } channel)
            {
                continue;
            }

            restarted++;
            if (watched)
            {
                _watch.Adopt(channel);
            }
        }

        var message = "The radio is back after a dropout";
        if (restore.Count > 0)
        {
            message += $"; {restarted} of {restore.Count} decoder(s) restarted";
        }

        if (wasRecording)
        {
            message += ". The recording stopped at the dropout and was not restarted";
        }

        _decoders.Report(message + ".");
        Status = $"{Status}. Back after a dropout.";
    }

    private void CancelReconnect()
    {
        var cts = Interlocked.Exchange(ref _reconnectCts, null);
        if (cts is null)
        {
            return;
        }

        cts.Cancel();
        IsReconnecting = false;
    }

    private void UpdateSpectrum()
    {
        // Scroll the waterfall down one row, then write the newest spectrum into the top row.
        Array.Copy(Waterfall, 0, Waterfall, FftSize, (WaterfallRows - 1) * FftSize);

        for (var bin = 0; bin < FftSize; bin++)
        {
            double value = _spectrumScratch[bin];
            SpectrumDb[bin] = value;
            Waterfall[0, bin] = value;
            _levelSpectrum[bin] = _levelSpectrumReady
                ? (0.9f * _levelSpectrum[bin]) + (0.1f * _spectrumScratch[bin])
                : _spectrumScratch[bin];
        }

        _levelSpectrumReady = true;

        _spectrumDirty = true;
    }

    private void Apply(Action<IRadioDevice> action)
    {
        var device = _device;
        if (device is null)
        {
            return;
        }

        try
        {
            action(device);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply radio setting");
            Status = ex.Message;
        }
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        // Runs once, from MainWindow.Closing on the UI thread. The host disposes singletons again
        // later on a worker thread, where touching the render timer or bound state is not allowed.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _levelTimer.Stop();
        _watchTimer.Stop();
        await StopAsync();
    }
}

/// <summary>A signal to name on the spectrum, at its frequency in Hz.</summary>
public sealed record SignalMarker(double FrequencyHz, string Label);

/// <summary>One entry in the simulator's list: a single sonde type, or all of them.</summary>
public sealed record SimulationChoice(string Name, IReadOnlyList<SondeSignalProfile> Profiles, string Description)
{
    public override string ToString() => Name;
}

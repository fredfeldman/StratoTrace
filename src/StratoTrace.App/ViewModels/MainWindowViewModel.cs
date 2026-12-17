using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using StratoTrace.App.Services;

namespace StratoTrace.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly AppSettingsStore _settingsStore;
    private readonly DispatcherTimer _saveTimer;

    /// <summary>Radio and Decode settings that are saved, shortly after they change.</summary>
    private static readonly HashSet<string> SavedRadioProperties =
    [
        nameof(RadioViewModel.SelectedDevice),
        nameof(RadioViewModel.SelectedAntenna),
        nameof(RadioViewModel.FrequencyMhz),
        nameof(RadioViewModel.SampleRate),
        nameof(RadioViewModel.Gain),
        nameof(RadioViewModel.AutomaticGain),
        nameof(RadioViewModel.AutoGain),
        nameof(RadioViewModel.FrequencyCorrectionPpm),
        nameof(RadioViewModel.BiasTee),
        nameof(RadioViewModel.CaptureDirectory),
        nameof(RadioViewModel.BandStartMhz),
        nameof(RadioViewModel.BandEndMhz),
    ];

    public MainWindowViewModel(
        RadioViewModel radio,
        DecodeViewModel decode,
        MapViewModel map,
        SondesViewModel sondes,
        SettingsViewModel settings,
        AppSettingsStore settingsStore)
    {
        Radio = radio;
        Decode = decode;
        Map = map;
        Sondes = sondes;
        Settings = settings;
        _settingsStore = settingsStore;

        // Saved shortly after a change, not only on close: a crash, log-off or shutdown does not
        // close the window normally. The delay groups slider drags into one write.
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SaveSettings();
        };

        var saved = settingsStore.Load();
        LoadedSettings = saved;
        _selectedTab = Math.Clamp(saved.SelectedTab ?? 0, 0, 4);
        if (saved is { WindowLeft: { } left, WindowTop: { } top, WindowWidth: { } width, WindowHeight: { } height })
        {
            WindowBounds = new System.Windows.Rect(left, top, width, height);
        }

        WindowMaximized = saved.WindowMaximized ?? false;
        Settings.ApplySettings(saved);
        Radio.ApplySettings(saved);
        Decode.ApplySettings(saved);
        Map.ApplySettings(saved);
        Map.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MapViewModel.ShowAllFlights)
                or nameof(MapViewModel.ShowReceivedPoints)
                or nameof(MapViewModel.FollowTarget)
                or nameof(MapViewModel.ShowTrack)
                or nameof(MapViewModel.ShowPrediction)
                or nameof(MapViewModel.ShowChaseVehicles)
                or nameof(MapViewModel.ShowRangeRing)
                or nameof(MapViewModel.BaseMap)
                or nameof(MapViewModel.ClearedAt))
            {
                SaveSettings();
            }
        };
        _ = Map.RestoreSavedFlightsAsync();

        // The receiver location is entered by hand; save it straight away rather than on exit.
        Settings.PropertyChanged += OnSettingsChanged;

        // The status bar summarises the radio and decoders, whichever tab is showing.
        Radio.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(RadioViewModel.Status) or nameof(RadioViewModel.IsStreaming))
            {
                UpdateStatusText();
            }

            if (e.PropertyName is { } name && SavedRadioProperties.Contains(name))
            {
                ScheduleSave();
            }
        };
        Decode.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DecodeViewModel.ActiveChannelCount) or nameof(DecodeViewModel.FrameCount))
            {
                UpdateStatusText();
            }

            if (e.PropertyName is nameof(DecodeViewModel.FrequencyMhz) or nameof(DecodeViewModel.SelectedSondeType))
            {
                ScheduleSave();
            }
        };
        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SettingsViewModel.SondeHubSummary))
            {
                UpdateStatusText();
            }
        };
    }

    public RadioViewModel Radio { get; }

    public DecodeViewModel Decode { get; }

    public MapViewModel Map { get; }

    public SondesViewModel Sondes { get; }

    public SettingsViewModel Settings { get; }

    [ObservableProperty]
    private string _statusText = "No device connected";

    /// <summary>The settings read at startup.</summary>
    public AppSettings LoadedSettings { get; }

    /// <summary>The tab showing; reopened on the next start.</summary>
    [ObservableProperty]
    private int _selectedTab;

    /// <summary>The window's normal (not maximised) bounds; null until known.</summary>
    public System.Windows.Rect? WindowBounds { get; set; }

    public bool WindowMaximized { get; set; }

    /// <summary>Something that went wrong at startup and limits what the app can do, or null.</summary>
    public string? StartupProblem
    {
        get => _startupProblem;
        set
        {
            _startupProblem = value;
            UpdateStatusText();
        }
    }

    private string? _startupProblem;

    partial void OnSelectedTabChanged(int value) => ScheduleSave();

    /// <summary>Writes the current settings of every tab to disk.</summary>
    public void SaveSettings()
    {
        _saveTimer.Stop();
        var settings = new AppSettings();
        settings = Settings.CaptureSettings(settings);
        settings = Radio.CaptureSettings(settings);
        settings = Decode.CaptureSettings(settings);
        settings = Map.CaptureSettings(settings);
        settings = settings with
        {
            SelectedTab = SelectedTab,
            WindowLeft = WindowBounds?.Left,
            WindowTop = WindowBounds?.Top,
            WindowWidth = WindowBounds?.Width,
            WindowHeight = WindowBounds?.Height,
            WindowMaximized = WindowMaximized,
        };
        _settingsStore.Save(settings);
    }

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void UpdateStatusText()
    {
        var radio = Radio.IsStreaming ? Radio.Status : "No device streaming";
        var decoding = Decode.ActiveChannelCount switch
        {
            0 => "not decoding",
            var n => $"decoding {n} sonde(s), {Decode.FrameCount} frame(s)",
        };

        // SondeHub problems show here too, not only on the Settings tab.
        var sondeHub = Settings.SondeHubSummary is { } summary ? $"  |  {summary}" : string.Empty;

        var problem = StartupProblem is { } text ? $"  |  {text}" : string.Empty;

        StatusText = $"{radio}  |  {decoding}{sondeHub}{problem}";
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.ReceiverLatitude)
            or nameof(SettingsViewModel.ReceiverLongitude)
            or nameof(SettingsViewModel.ReceiverAltitudeMeters)
            or nameof(SettingsViewModel.UnitSystem)
            or nameof(SettingsViewModel.SondeHubEnabled)
            or nameof(SettingsViewModel.SondeHubCallsign)
            or nameof(SettingsViewModel.SondeHubAntenna)
            or nameof(SettingsViewModel.SondeHubContactEmail)
            or nameof(SettingsViewModel.SondeHubShareStation)
            or nameof(SettingsViewModel.SondeHubTestMode)
            or nameof(SettingsViewModel.AeroHubFeedEnabled)
            or nameof(SettingsViewModel.AeroHubFeedPort)
            or nameof(SettingsViewModel.AeroHubFeedAllowNetwork))
        {
            SaveSettings();
        }
    }
}

using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using StratoTrace.App.Services;

namespace StratoTrace.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly AppSettingsStore _settingsStore;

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

        var saved = settingsStore.Load();
        Settings.ApplySettings(saved);
        Radio.ApplySettings(saved);
        Decode.ApplySettings(saved);
        Map.ApplySettings(saved);
        Map.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MapViewModel.ShowAllFlights)
                or nameof(MapViewModel.ShowReceivedPoints)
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
        };
        Decode.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DecodeViewModel.ActiveChannelCount) or nameof(DecodeViewModel.FrameCount))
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

    /// <summary>Writes the current settings of every tab to disk.</summary>
    public void SaveSettings()
    {
        var settings = new AppSettings();
        settings = Settings.CaptureSettings(settings);
        settings = Radio.CaptureSettings(settings);
        settings = Decode.CaptureSettings(settings);
        settings = Map.CaptureSettings(settings);
        _settingsStore.Save(settings);
    }

    private void UpdateStatusText()
    {
        var radio = Radio.IsStreaming ? Radio.Status : "No device streaming";
        var decoding = Decode.ActiveChannelCount switch
        {
            0 => "not decoding",
            var n => $"decoding {n} sonde(s), {Decode.FrameCount} frame(s)",
        };

        StatusText = $"{radio}  |  {decoding}";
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
            or nameof(SettingsViewModel.SondeHubTestMode))
        {
            SaveSettings();
        }
    }
}

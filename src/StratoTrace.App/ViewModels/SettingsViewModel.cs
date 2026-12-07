using System.Diagnostics;
using System.IO;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StratoTrace.App.Services;
using StratoTrace.Core;
using StratoTrace.Data.SondeHub;

namespace StratoTrace.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    public const string SoftwareName = "StratoTrace";

    private readonly SondeHubUploader _sondeHub;

    public SettingsViewModel(SondeHubUploader sondeHub)
    {
        _sondeHub = sondeHub;
        _sondeHub.StatusChanged += (_, _) =>
            App.Current?.Dispatcher.InvokeAsync(RefreshSondeHubStatus);
        _sondeHub.CountsChanged += (_, _) =>
            App.Current?.Dispatcher.InvokeAsync(RefreshSondeHubStatus);

        RefreshSondeHubStatus();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StationError))]
    private double _receiverLatitude;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StationError))]
    private double _receiverLongitude;

    private bool IsLatitudeValid => ReceiverLatitude is >= -90 and <= 90;

    private bool IsLongitudeValid => ReceiverLongitude is >= -180 and <= 180;

    /// <summary>What is wrong with the station position as entered, or null if nothing is.</summary>
    public string? StationError =>
        !IsLatitudeValid ? $"Latitude {ReceiverLatitude} is not between -90 and 90. Check it isn't swapped with longitude."
        : !IsLongitudeValid ? $"Longitude {ReceiverLongitude} is not between -180 and 180."
        : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReceiverAltitudeDisplay))]
    private double _receiverAltitudeMeters;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReceiverAltitudeDisplay))]
    [NotifyPropertyChangedFor(nameof(AltitudeUnit))]
    private UnitSystem _unitSystem = UnitSystem.Metric;

    public IReadOnlyList<UnitSystem> UnitSystems { get; } = Enum.GetValues<UnitSystem>();

    public string AltitudeUnit => Units.Label(Quantity.Altitude, UnitSystem);

    /// <summary>The station altitude in the user's unit; stored in metres.</summary>
    public double ReceiverAltitudeDisplay
    {
        get => Math.Round(Units.Convert(Quantity.Altitude, ReceiverAltitudeMeters, UnitSystem), 1);
        set => ReceiverAltitudeMeters = UnitSystem == UnitSystem.Metric ? value : value / Units.FeetPerMeter;
    }

    [ObservableProperty]
    private bool _sondeHubEnabled;

    [ObservableProperty]
    private string _sondeHubCallsign = string.Empty;

    [ObservableProperty]
    private string _sondeHubAntenna = string.Empty;

    [ObservableProperty]
    private string _sondeHubContactEmail = string.Empty;

    [ObservableProperty]
    private bool _sondeHubShareStation = true;

    /// <summary>
    /// On until SondeHub has approved StratoTrace: they block uploads from new software until
    /// they have checked sample logs, and test uploads are validated but not stored.
    /// </summary>
    [ObservableProperty]
    private bool _sondeHubTestMode = true;

    [ObservableProperty]
    private string _sondeHubStatus = string.Empty;

    /// <summary>A few words on SondeHub uploading for the status bar; null while uploads are off.</summary>
    [ObservableProperty]
    private string? _sondeHubSummary;

    public static string SoftwareVersion { get; } = ReadVersion();

    public static string SondeHubLogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StratoTrace",
        "sondehub");

    public void ApplySettings(AppSettings settings)
    {
        ReceiverLatitude = settings.ReceiverLatitude ?? ReceiverLatitude;
        ReceiverLongitude = settings.ReceiverLongitude ?? ReceiverLongitude;
        ReceiverAltitudeMeters = settings.ReceiverAltitudeMeters ?? ReceiverAltitudeMeters;
        SondeHubEnabled = settings.SondeHubEnabled ?? SondeHubEnabled;
        SondeHubCallsign = settings.SondeHubCallsign ?? SondeHubCallsign;
        SondeHubAntenna = settings.SondeHubAntenna ?? SondeHubAntenna;
        SondeHubContactEmail = settings.SondeHubContactEmail ?? SondeHubContactEmail;
        SondeHubShareStation = settings.SondeHubShareStation ?? SondeHubShareStation;
        SondeHubTestMode = settings.SondeHubTestMode ?? SondeHubTestMode;
        if (Enum.TryParse<UnitSystem>(settings.UnitSystem, ignoreCase: true, out var units))
        {
            UnitSystem = units;
        }

        ConfigureSondeHub();
        UpdateDisplayPreferences();
    }

    public AppSettings CaptureSettings(AppSettings settings) => settings with
    {
        // An impossible position is not saved; it would be sent to SondeHub as the station.
        ReceiverLatitude = StationError is null ? ReceiverLatitude : settings.ReceiverLatitude,
        ReceiverLongitude = StationError is null ? ReceiverLongitude : settings.ReceiverLongitude,
        ReceiverAltitudeMeters = ReceiverAltitudeMeters,
        SondeHubEnabled = SondeHubEnabled,
        SondeHubCallsign = SondeHubCallsign,
        SondeHubAntenna = SondeHubAntenna,
        SondeHubContactEmail = SondeHubContactEmail,
        SondeHubShareStation = SondeHubShareStation,
        SondeHubTestMode = SondeHubTestMode,
        UnitSystem = UnitSystem.ToString(),
    };

    partial void OnReceiverLatitudeChanged(double value) => OnStationChanged();

    partial void OnReceiverLongitudeChanged(double value) => OnStationChanged();

    partial void OnReceiverAltitudeMetersChanged(double value) => OnStationChanged();

    partial void OnUnitSystemChanged(UnitSystem value) => UpdateDisplayPreferences();

    private void OnStationChanged()
    {
        ConfigureSondeHub();
        UpdateDisplayPreferences();
    }

    private void UpdateDisplayPreferences()
    {
        DisplayPreferences.Current.UnitSystem = UnitSystem;
        DisplayPreferences.Current.SetStation(ReceiverLatitude, ReceiverLongitude, ReceiverAltitudeMeters);
    }

    partial void OnSondeHubEnabledChanged(bool value) => ConfigureSondeHub();

    partial void OnSondeHubCallsignChanged(string value) => ConfigureSondeHub();

    partial void OnSondeHubAntennaChanged(string value) => ConfigureSondeHub();

    partial void OnSondeHubContactEmailChanged(string value) => ConfigureSondeHub();

    partial void OnSondeHubShareStationChanged(bool value) => ConfigureSondeHub();

    partial void OnSondeHubTestModeChanged(bool value) => ConfigureSondeHub();

    private void ConfigureSondeHub()
    {
        var hasPosition = (ReceiverLatitude != 0 || ReceiverLongitude != 0) && StationError is null;
        var station = new SondeHubStation
        {
            SoftwareName = SoftwareName,
            SoftwareVersion = SoftwareVersion,
            Callsign = SondeHubCallsign.Trim(),
            Position = SondeHubShareStation && hasPosition
                ? (ReceiverLatitude, ReceiverLongitude, ReceiverAltitudeMeters)
                : null,
            Antenna = string.IsNullOrWhiteSpace(SondeHubAntenna) ? null : SondeHubAntenna.Trim(),
            ContactEmail = string.IsNullOrWhiteSpace(SondeHubContactEmail) ? null : SondeHubContactEmail.Trim(),
            TestMode = SondeHubTestMode,
        };

        _sondeHub.Configure(SondeHubEnabled, SondeHubShareStation, station);
        RefreshSondeHubStatus();
    }

    private void RefreshSondeHubStatus()
    {
        if (!SondeHubEnabled)
        {
            SondeHubStatus = "Uploads are off.";
            SondeHubSummary = null;
            return;
        }

        if (string.IsNullOrWhiteSpace(SondeHubCallsign))
        {
            SondeHubStatus = "Enter a callsign to start uploading.";
            SondeHubSummary = "SondeHub: no callsign, not uploading";
            return;
        }

        var mode = SondeHubTestMode ? "Test uploads (checked by SondeHub, not stored)" : "Uploading";
        var counts = $"{_sondeHub.FramesUploaded:N0} frame(s) sent, {_sondeHub.FramesRejected:N0} held back";

        // Why frames are held back matters most when none get through (wrong PC clock, no GPS fix).
        var heldBack = _sondeHub.LastHeldBackReason is { } reason
            ? $"  |  last held back: {reason}"
            : string.Empty;
        var last = _sondeHub.LastStatus is { } status
            ? $"  |  {status.At.ToLocalTime():HH:mm:ss} {status.Message}"
            : string.Empty;

        SondeHubStatus = $"{mode}  |  {counts}{last}{heldBack}";

        var problem = _sondeHub.LastStatus is { Succeeded: false } failed
            ? $", failed {failed.At.ToLocalTime():HH:mm}"
            : _sondeHub.FramesUploaded == 0 && _sondeHub.FramesRejected > 0
                ? ", all held back (see Settings)"
                : string.Empty;
        SondeHubSummary = $"SondeHub{(SondeHubTestMode ? " test" : string.Empty)}: {_sondeHub.FramesUploaded:N0} sent{problem}";
    }

    [RelayCommand]
    private static void OpenSondeHubLog()
    {
        Directory.CreateDirectory(SondeHubLogDirectory);
        Process.Start(new ProcessStartInfo(SondeHubLogDirectory) { UseShellExecute = true });
    }

    private static string ReadVersion()
    {
        var version = typeof(SettingsViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(SettingsViewModel).Assembly.GetName().Version?.ToString()
            ?? "0.0.0";

        // Drop the "+commit" build metadata the SDK appends.
        var plus = version.IndexOf('+');
        return plus >= 0 ? version[..plus] : version;
    }
}

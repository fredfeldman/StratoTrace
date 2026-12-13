using System.Diagnostics;
using System.IO;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StratoTrace.App.Services;
using StratoTrace.Core;
using StratoTrace.Data.AeroHub;
using StratoTrace.Data.SondeHub;

namespace StratoTrace.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    public const string SoftwareName = "StratoTrace";

    private readonly SondeHubUploader _sondeHub;
    private readonly AeroHubSondeFeed _aeroHub;

    public SettingsViewModel(SondeHubUploader sondeHub, AeroHubSondeFeed aeroHub)
    {
        _sondeHub = sondeHub;
        _aeroHub = aeroHub;
        _aeroHub.StatusChanged += (_, _) =>
            App.Current?.Dispatcher.InvokeAsync(RefreshAeroHubStatus);
        _sondeHub.StatusChanged += (_, _) =>
            App.Current?.Dispatcher.InvokeAsync(RefreshSondeHubStatus);
        _sondeHub.CountsChanged += (_, _) =>
            App.Current?.Dispatcher.InvokeAsync(RefreshSondeHubStatus);

        RefreshSondeHubStatus();
        RefreshAeroHubStatus();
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

    /// <summary>
    /// Off until SondeHub has validated StratoTrace's sample data: nothing is sent to SondeHub,
    /// and the upload box is greyed out. Set to true once SondeHub allows StratoTrace.
    /// </summary>
    public static readonly bool SondeHubUploadsAvailable = false;

    /// <summary>For binding: whether the SondeHub upload box can be ticked.</summary>
    public bool CanUploadToSondeHub => SondeHubUploadsAvailable;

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

    /// <summary>Serve decoded sondes to AeroHub (a local HTTP snapshot and event stream).</summary>
    [ObservableProperty]
    private bool _aeroHubFeedEnabled;

    [ObservableProperty]
    private int _aeroHubFeedPort = AeroHubSondeFeed.DefaultPort;

    /// <summary>Let AeroHub on another computer connect, not only one on this computer.</summary>
    [ObservableProperty]
    private bool _aeroHubFeedAllowNetwork;

    [ObservableProperty]
    private string _aeroHubStatus = string.Empty;

    /// <summary>The address to enter in AeroHub, for the Copy button; null while the feed is off.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyAeroHubAddressCommand))]
    private string? _aeroHubFeedAddress;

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
        // While uploads are unavailable the box shows unticked; the saved choice is kept for later.
        SondeHubEnabled = SondeHubUploadsAvailable && (settings.SondeHubEnabled ?? SondeHubEnabled);
        SondeHubCallsign = settings.SondeHubCallsign ?? SondeHubCallsign;
        SondeHubAntenna = settings.SondeHubAntenna ?? SondeHubAntenna;
        SondeHubContactEmail = settings.SondeHubContactEmail ?? SondeHubContactEmail;
        SondeHubShareStation = settings.SondeHubShareStation ?? SondeHubShareStation;
        SondeHubTestMode = settings.SondeHubTestMode ?? SondeHubTestMode;
        if (Enum.TryParse<UnitSystem>(settings.UnitSystem, ignoreCase: true, out var units))
        {
            UnitSystem = units;
        }

        AeroHubFeedEnabled = settings.AeroHubFeedEnabled ?? AeroHubFeedEnabled;
        AeroHubFeedPort = settings.AeroHubFeedPort ?? AeroHubFeedPort;
        AeroHubFeedAllowNetwork = settings.AeroHubFeedAllowNetwork ?? AeroHubFeedAllowNetwork;

        ConfigureSondeHub();
        ConfigureAeroHub();
        UpdateDisplayPreferences();
    }

    public AppSettings CaptureSettings(AppSettings settings) => settings with
    {
        // An impossible position is not saved; it would be sent to SondeHub as the station.
        ReceiverLatitude = StationError is null ? ReceiverLatitude : settings.ReceiverLatitude,
        ReceiverLongitude = StationError is null ? ReceiverLongitude : settings.ReceiverLongitude,
        ReceiverAltitudeMeters = ReceiverAltitudeMeters,
        SondeHubEnabled = SondeHubUploadsAvailable ? SondeHubEnabled : settings.SondeHubEnabled,
        SondeHubCallsign = SondeHubCallsign,
        SondeHubAntenna = SondeHubAntenna,
        SondeHubContactEmail = SondeHubContactEmail,
        SondeHubShareStation = SondeHubShareStation,
        SondeHubTestMode = SondeHubTestMode,
        AeroHubFeedEnabled = AeroHubFeedEnabled,
        AeroHubFeedPort = IsValidPort(AeroHubFeedPort) ? AeroHubFeedPort : settings.AeroHubFeedPort,
        AeroHubFeedAllowNetwork = AeroHubFeedAllowNetwork,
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

        // While uploads are unavailable the uploader only logs, so run it whenever there is a
        // callsign: the log is the sample data SondeHub needs to validate StratoTrace.
        _sondeHub.Configure(SondeHubUploadsAvailable ? SondeHubEnabled : true, SondeHubShareStation, station);
        RefreshSondeHubStatus();
    }

    private void RefreshSondeHubStatus()
    {
        if (!SondeHubUploadsAvailable)
        {
            SondeHubStatus = string.IsNullOrWhiteSpace(SondeHubCallsign)
                ? "Nothing is sent to SondeHub. Enter a callsign to log sample data for validation."
                : $"Nothing is sent to SondeHub  |  {_sondeHub.FramesLogged:N0} frame(s) logged for validation, {_sondeHub.FramesRejected:N0} held back"
                  + (_sondeHub.LastHeldBackReason is { } why ? $"  |  last held back: {why}" : string.Empty);
            SondeHubSummary = null;
            return;
        }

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

    partial void OnAeroHubFeedEnabledChanged(bool value) => ConfigureAeroHub();

    partial void OnAeroHubFeedPortChanged(int value) => ConfigureAeroHub();

    partial void OnAeroHubFeedAllowNetworkChanged(bool value) => ConfigureAeroHub();

    private static bool IsValidPort(int port) => port is >= 1024 and <= 65535;

    private async void ConfigureAeroHub()
    {
        if (AeroHubFeedEnabled && !IsValidPort(AeroHubFeedPort))
        {
            await _aeroHub.ConfigureAsync(false, _aeroHub.Port, AeroHubFeedAllowNetwork);
            RefreshAeroHubStatus();
            return;
        }

        try
        {
            await _aeroHub.ConfigureAsync(AeroHubFeedEnabled, AeroHubFeedPort, AeroHubFeedAllowNetwork);
        }
        catch (ObjectDisposedException)
        {
            // The app is closing.
        }

        RefreshAeroHubStatus();
    }

    private void RefreshAeroHubStatus()
    {
        if (!AeroHubFeedEnabled)
        {
            AeroHubStatus = "Off.";
            AeroHubFeedAddress = null;
            return;
        }

        if (!IsValidPort(AeroHubFeedPort))
        {
            AeroHubStatus = $"Port {AeroHubFeedPort} can't be used: choose one from 1024 to 65535.";
            AeroHubFeedAddress = null;
            return;
        }

        if (!_aeroHub.IsRunning)
        {
            AeroHubStatus = _aeroHub.LastError ?? "Starting...";
            AeroHubFeedAddress = null;
            return;
        }

        var host = AeroHubFeedAllowNetwork ? Environment.MachineName.ToLowerInvariant() : "localhost";
        AeroHubFeedAddress = $"http://{host}:{_aeroHub.Port}";
        var clients = _aeroHub.ClientCount switch
        {
            0 => "AeroHub not connected",
            1 => "AeroHub connected",
            var n => $"{n} clients connected",
        };
        AeroHubStatus = $"Serving {AeroHubFeedAddress}  |  {clients}";
    }

    private bool CanCopyAeroHubAddress() => AeroHubFeedAddress is not null;

    [RelayCommand(CanExecute = nameof(CanCopyAeroHubAddress))]
    private void CopyAeroHubAddress()
    {
        if (AeroHubFeedAddress is { } address)
        {
            System.Windows.Clipboard.SetText(address);
        }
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

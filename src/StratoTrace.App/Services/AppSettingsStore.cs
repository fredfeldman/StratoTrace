using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace StratoTrace.App.Services;

/// <summary>User settings that survive a restart. Every field is optional so old files still load.</summary>
public sealed record AppSettings
{
    public double? ReceiverLatitude { get; init; }

    public double? ReceiverLongitude { get; init; }

    public string? DeviceString { get; init; }

    public string? Antenna { get; init; }

    public double? FrequencyMhz { get; init; }

    public double? SampleRate { get; init; }

    /// <summary>The sample rates the radio in <see cref="SampleRatesDevice"/> offered when last opened.</summary>
    public double[]? SampleRates { get; init; }

    public string? SampleRatesDevice { get; init; }

    public double? Gain { get; init; }

    public bool? AutomaticGain { get; init; }

    public double? FrequencyCorrectionPpm { get; init; }

    public bool? BiasTee { get; init; }

    public string? CaptureDirectory { get; init; }

    public double? BandStartMhz { get; init; }

    public double? BandEndMhz { get; init; }

    public double? DecodeFrequencyMhz { get; init; }

    public string? DecodeSondeType { get; init; }

    public double? ReceiverAltitudeMeters { get; init; }

    public bool? SondeHubEnabled { get; init; }

    public string? SondeHubCallsign { get; init; }

    public string? SondeHubAntenna { get; init; }

    public string? SondeHubContactEmail { get; init; }

    public bool? SondeHubShareStation { get; init; }

    public bool? SondeHubTestMode { get; init; }

    public bool? AeroHubFeedEnabled { get; init; }

    public int? AeroHubFeedPort { get; init; }

    public bool? AeroHubFeedAllowNetwork { get; init; }

    /// <summary>"Metric" or "Imperial".</summary>
    public string? UnitSystem { get; init; }

    public bool? MapShowAllFlights { get; init; }

    public bool? MapShowReceivedPoints { get; init; }

    /// <summary>When the map was last cleared; saved flights from before then are not reloaded.</summary>
    public DateTimeOffset? FlightsClearedAt { get; init; }

    public bool? MapFollow { get; init; }

    public bool? MapShowTrack { get; init; }

    public bool? MapShowPrediction { get; init; }

    /// <summary>Show SondeHub chase cars on the map. Off unless the user turns it on.</summary>
    public bool? MapShowChaseVehicles { get; init; }

    /// <summary>Draw a ring around the station at the farthest distance a sonde was received.</summary>
    public bool? MapShowRangeRing { get; init; }

    /// <summary>The base map: "Map" (OpenStreetMap) or "Aerial" (satellite imagery).</summary>
    public string? MapBaseMap { get; init; }

    /// <summary>The main window's normal (not maximised) bounds, in device-independent units.</summary>
    public double? WindowLeft { get; init; }

    public double? WindowTop { get; init; }

    public double? WindowWidth { get; init; }

    public double? WindowHeight { get; init; }

    public bool? WindowMaximized { get; init; }

    /// <summary>Index of the tab that was open when the app closed.</summary>
    public int? SelectedTab { get; init; }
}

/// <summary>Loads and saves <see cref="AppSettings"/> as JSON under LocalApplicationData.</summary>
public sealed class AppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly ILogger<AppSettingsStore> _logger;
    private readonly object _gate = new();

    public AppSettingsStore(ILogger<AppSettingsStore> logger)
        : this(DefaultPath, logger)
    {
    }

    public AppSettingsStore(string path, ILogger<AppSettingsStore> logger)
    {
        Path = path;
        _logger = logger;
    }

    public static string DefaultPath { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StratoTrace",
        "settings.json");

    public string Path { get; }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(Path))
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path), JsonOptions)
                    ?? new AppSettings();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // A corrupt settings file must not stop the app; fall back to defaults.
            _logger.LogWarning(ex, "Could not read settings from {Path}", Path);
        }

        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);

                // Write then swap, so a crash mid-write never leaves a truncated file.
                var temp = Path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
                File.Move(temp, Path, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save settings to {Path}", Path);
        }
    }
}

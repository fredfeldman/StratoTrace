using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using StratoTrace.App.Services;
using StratoTrace.Core;
using StratoTrace.Data;
using StratoTrace.Export;

namespace StratoTrace.App.ViewModels;

public sealed partial class MapViewModel : ObservableObject
{
    private readonly SondeTrackService _tracks;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly LandingPredictor _predictor = new();
    private readonly DispatcherTimer _redrawTimer;
    private volatile bool _dirty;

    public MapViewModel(
        SondeTrackService tracks,
        SettingsViewModel settings,
        IServiceScopeFactory scopeFactory)
    {
        _tracks = tracks;
        _scopeFactory = scopeFactory;
        ReceiverLatitude = settings.ReceiverLatitude;
        ReceiverLongitude = settings.ReceiverLongitude;
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SettingsViewModel.ReceiverLatitude)
                or nameof(SettingsViewModel.ReceiverLongitude))
            {
                ReceiverLatitude = settings.ReceiverLatitude;
                ReceiverLongitude = settings.ReceiverLongitude;
                MapDataChanged?.Invoke(this, EventArgs.Empty);
            }
        };
        _tracks.TrackAdded += OnTrackAdded;
        _tracks.TrackUpdated += OnTrackUpdated;

        // Redraw on a timer rather than per frame; sondes report about once a second but a
        // replayed capture can arrive far faster.
        _redrawTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _redrawTimer.Tick += (_, _) =>
        {
            if (!_dirty)
            {
                return;
            }

            _dirty = false;
            RefreshSummary();
            MapDataChanged?.Invoke(this, EventArgs.Empty);
        };
        _redrawTimer.Start();
    }

    /// <summary>Raised on the UI thread when the map layers should be rebuilt.</summary>
    public event EventHandler? MapDataChanged;

    public ObservableCollection<FlightTrack> Tracks { get; } = [];

    [ObservableProperty]
    private FlightTrack? _selectedTrack;

    [ObservableProperty]
    private bool _followTarget = true;

    [ObservableProperty]
    private bool _showTrack = true;

    [ObservableProperty]
    private string _summary = "No flights yet. Decode a sonde to plot its track.";

    [ObservableProperty]
    private string _phase = "-";

    [ObservableProperty]
    private bool _showPrediction = true;

    [ObservableProperty]
    private string _predictionSummary = "No landing prediction yet.";

    /// <summary>Simulated descent path, for the map to draw.</summary>
    public LandingPrediction? Prediction { get; private set; }

    [ObservableProperty]
    private double _receiverLatitude;

    [ObservableProperty]
    private double _receiverLongitude;

    public bool HasReceiverLocation => ReceiverLatitude != 0 || ReceiverLongitude != 0;

    public ObservableCollection<LaunchSite> LaunchSites { get; } = [];

    public async Task LoadLaunchSitesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<SondeCatalog>();
            var sites = await catalog.GetLaunchSitesAsync(cancellationToken);

            LaunchSites.Clear();
            foreach (var site in sites)
            {
                LaunchSites.Add(site);
            }

            MapDataChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private void ZoomToFlight() => ZoomRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Raised when the view should fit the whole track in the viewport.</summary>
    public event EventHandler? ZoomRequested;

    [RelayCommand]
    private void ClearTracks()
    {
        _tracks.Clear();
        Tracks.Clear();
        SelectedTrack = null;
        Summary = "Cleared.";
        Phase = "-";
        MapDataChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Default location for exported flights.</summary>
    public static string ExportDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "StratoTrace",
        "flights");

    [RelayCommand]
    private async Task ExportKmlAsync() =>
        await ExportAsync("kml", "Google Earth (*.kml)|*.kml", KmlWriter.WriteAsync);

    [RelayCommand]
    private async Task ExportGpxAsync() =>
        await ExportAsync("gpx", "GPX track (*.gpx)|*.gpx", GpxWriter.WriteAsync);

    private async Task ExportAsync(
        string extension,
        string filter,
        Func<string, FlightTrack, CancellationToken, Task> write)
    {
        var track = SelectedTrack;
        if (track is null || track.PointCount == 0)
        {
            Summary = "Nothing to export yet.";
            return;
        }

        Directory.CreateDirectory(ExportDirectory);

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export flight",
            Filter = filter,
            InitialDirectory = ExportDirectory,
            FileName = $"{track.SerialNumber}_{track.FirstSeen:yyyyMMdd-HHmm}.{extension}",
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            await write(dialog.FileName, track, CancellationToken.None);
            Summary = $"Exported {track.PointCount} point(s) to {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            Summary = $"Export failed: {ex.Message}";
        }
    }

    partial void OnSelectedTrackChanged(FlightTrack? value)
    {
        RefreshSummary();
        MapDataChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnTrackAdded(object? sender, FlightTrack track) =>
        App.Current?.Dispatcher.InvokeAsync(() =>
        {
            Tracks.Add(track);
            if (ShouldSwitchTo(track))
            {
                SelectedTrack = track;
            }
        });

    private void OnTrackUpdated(object? sender, TrackUpdatedEventArgs e)
    {
        if (ReferenceEquals(SelectedTrack, e.Track))
        {
            _dirty = true;
            return;
        }

        // Follow whichever flight is currently reporting: with Follow on, move off a flight that
        // has landed or gone quiet, rather than staying on the first sonde ever heard.
        App.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (ShouldSwitchTo(e.Track))
            {
                SelectedTrack = e.Track;
            }
        });
    }

    /// <summary>How long a flight may go unheard before Follow moves to another one.</summary>
    private static readonly TimeSpan FollowStaleAfter = TimeSpan.FromMinutes(2);

    private bool ShouldSwitchTo(FlightTrack candidate)
    {
        var current = SelectedTrack;
        if (current is null)
        {
            return true;
        }

        if (!FollowTarget || ReferenceEquals(current, candidate))
        {
            return false;
        }

        return current.Phase == FlightPhase.Landed
            || DateTimeOffset.UtcNow - current.LastSeen > FollowStaleAfter;
    }

    private void RefreshSummary()
    {
        var track = SelectedTrack;
        if (track?.Latest is null)
        {
            Summary = "No flights yet. Decode a sonde to plot its track.";
            Phase = "-";
            Prediction = null;
            PredictionSummary = "No landing prediction yet.";
            return;
        }

        var latest = track.Latest;
        Summary =
            $"{track.SerialNumber}  |  {latest.AltitudeMeters:N0} m  |  " +
            $"{latest.VerticalVelocity:+0.0;-0.0} m/s  |  {track.PointCount} points" +
            (track.BurstAltitudeMeters is { } burst ? $"  |  burst {burst:N0} m" : string.Empty);

        Phase = track.Phase.ToString();
        RefreshPrediction(track);
    }

    private void RefreshPrediction(FlightTrack track)
    {
        if (!ShowPrediction)
        {
            Prediction = null;
            PredictionSummary = "Prediction disabled.";
            return;
        }

        try
        {
            Prediction = _predictor.Predict(track);
        }
        catch (Exception)
        {
            Prediction = null;
        }

        if (Prediction is null)
        {
            PredictionSummary = "Not enough data to predict a landing.";
            return;
        }

        var qualifier = Prediction.IsDescending
            ? "Landing"
            : $"If it bursts at {new LandingPredictorOptions().AssumedBurstAltitudeMeters / 1000:F0} km, landing";

        PredictionSummary =
            $"{qualifier} near {Prediction.Latitude:F4}, {Prediction.Longitude:F4}  |  " +
            $"{Prediction.DistanceFromCurrentMeters / 1000:F1} km " +
            $"bearing {Prediction.BearingFromCurrentDegrees:F0}°  |  " +
            $"in {Prediction.TimeRemaining:hh\\:mm\\:ss}";
    }
}

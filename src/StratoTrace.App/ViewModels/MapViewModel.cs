using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using StratoTrace.App.Services;
using StratoTrace.Core;
using StratoTrace.Data;
using StratoTrace.Data.SondeHub;
using StratoTrace.Export;

namespace StratoTrace.App.ViewModels;

public sealed partial class MapViewModel : ObservableObject
{
    private readonly SondeTrackService _tracks;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ChaseVehicleFeed _chaseFeed;
    private readonly ChaseVehicleTracker _chaseTracker = new();
    private ChaseVehicleFetch? _lastChaseFetch;
    private readonly LandingPredictor _predictor = new();
    private readonly DispatcherTimer _redrawTimer;
    private volatile bool _dirty;

    public MapViewModel(
        SondeTrackService tracks,
        SettingsViewModel settings,
        IServiceScopeFactory scopeFactory,
        ChaseVehicleFeed chaseFeed)
    {
        _tracks = tracks;
        _scopeFactory = scopeFactory;
        _chaseFeed = chaseFeed;
        _chaseFeed.Fetched += OnChaseVehiclesFetched;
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

                // The record is measured from the station, so a new position needs it worked out again.
                _ = RebuildRangeAsync(delay: TimeSpan.FromSeconds(1));
            }
        };
        _tracks.TrackAdded += OnTrackAdded;
        _tracks.TrackUpdated += OnTrackUpdated;
        _tracks.TracksRestored += OnTracksRestored;

        // Units or station position changed: re-word the summary and redraw the altitude plot.
        DisplayPreferences.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DisplayPreferences.Revision))
            {
                RefreshSummary();
                UpdateRangeStatus();
                MapDataChanged?.Invoke(this, EventArgs.Empty);
            }
        };

        // Redraw on a timer rather than per frame; sondes report about once a second but a
        // replayed capture can arrive far faster.
        _redrawTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _redrawTimer.Tick += (_, _) =>
        {
            // The time left to landing counts down between frames, so re-word it once a second.
            if (++_ticks % 4 == 0)
            {
                FormatPrediction();
            }

            // Drop chase cars that stop reporting, and follow the sondes they're searched around.
            if (_ticks % 20 == 0 && ShowChaseVehicles)
            {
                RefreshChaseVehicles();
            }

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

    private int _ticks;

    // The flight the user picked by hand. Follow then leaves it alone rather than moving to
    // another sonde, until Follow is turned off and on again or the map is cleared.
    private FlightTrack? _pinnedTrack;
    private bool _selectingAutomatically;

    /// <summary>Raised on the UI thread when the map layers should be rebuilt.</summary>
    public event EventHandler? MapDataChanged;

    /// <summary>Every flight on the map: reloaded ones first, oldest first, then those heard now.</summary>
    public ObservableCollection<FlightEntry> Flights { get; } = [];

    /// <summary>The flight the summary, altitude plot and prediction describe.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedTrack))]
    private FlightEntry? _selectedFlight;

    public FlightTrack? SelectedTrack => SelectedFlight?.Track;

    /// <summary>Draw every flight, each in its own colour, not just the selected one.</summary>
    [ObservableProperty]
    private bool _showAllFlights;

    /// <summary>Mark each position where a frame was received along the trace.</summary>
    [ObservableProperty]
    private bool _showReceivedPoints = true;

    /// <summary>When the map was last cleared; saved flights from before then are not reloaded.</summary>
    public DateTimeOffset? ClearedAt { get; private set; }

    private int _nextColor;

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

    /// <summary>Draw the SondeHub chase cars near the station or the sondes.</summary>
    [ObservableProperty]
    private bool _showChaseVehicles;

    /// <summary>The chase cars to draw.</summary>
    public IReadOnlyList<ChaseVehicle> ChaseVehicles { get; private set; } = [];

    /// <summary>A short note on the chase cars: how many, or why there are none.</summary>
    [ObservableProperty]
    private string _chaseStatus = string.Empty;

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

    public void ApplySettings(AppSettings settings)
    {
        ShowAllFlights = settings.MapShowAllFlights ?? ShowAllFlights;
        ShowReceivedPoints = settings.MapShowReceivedPoints ?? ShowReceivedPoints;
        FollowTarget = settings.MapFollow ?? FollowTarget;
        ShowTrack = settings.MapShowTrack ?? ShowTrack;
        ShowPrediction = settings.MapShowPrediction ?? ShowPrediction;
        ShowChaseVehicles = settings.MapShowChaseVehicles ?? ShowChaseVehicles;
        ShowRangeRing = settings.MapShowRangeRing ?? ShowRangeRing;
        BaseMap = Enum.TryParse<BaseMap>(settings.MapBaseMap, out var baseMap) && Enum.IsDefined(baseMap)
            ? baseMap
            : BaseMap;
        ClearedAt = settings.FlightsClearedAt;
    }

    public AppSettings CaptureSettings(AppSettings settings) => settings with
    {
        MapShowAllFlights = ShowAllFlights,
        MapShowReceivedPoints = ShowReceivedPoints,
        MapFollow = FollowTarget,
        MapShowTrack = ShowTrack,
        MapShowPrediction = ShowPrediction,
        MapShowChaseVehicles = ShowChaseVehicles,
        MapShowRangeRing = ShowRangeRing,
        MapBaseMap = BaseMap.ToString(),
        FlightsClearedAt = ClearedAt,
    };

    /// <summary>Reloads the flights logged by earlier sessions, so the map survives a restart.</summary>
    public async Task RestoreSavedFlightsAsync()
    {
        try
        {
            var notBefore = ClearedAt;
            var frames = await Task.Run(() => FlightHistory.Load(notBefore));
            var restored = await Task.Run(() => _tracks.Restore(frames));
            Serilog.Log.Information(
                "Reloaded {Flights} saved flight(s) from {Frames} logged frame(s)", restored.Count, frames.Count);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not reload saved flights");
        }

        await RebuildRangeAsync(TimeSpan.Zero);
    }

    // ---- Base map ----

    /// <summary>The base maps offered on the Map tab, in the order they are listed.</summary>
    public static IReadOnlyList<BaseMap> BaseMaps { get; } = [BaseMap.Map, BaseMap.Aerial];

    /// <summary>The tiles drawn under the flights: the street map or aerial imagery.</summary>
    [ObservableProperty]
    private BaseMap _baseMap = BaseMap.Map;

    // ---- Farthest reception ----

    private ReceptionRange? _range;
    private int _rangeVersion;

    /// <summary>Draw a ring around the station at the farthest distance a sonde was received.</summary>
    [ObservableProperty]
    private bool _showRangeRing = true;

    /// <summary>The station's farthest reception, or null when there is none or no station position.</summary>
    public ReceptionRecord? RangeRecord => _range?.Best;

    /// <summary>The farthest reception in words, beside the Range ring box.</summary>
    [ObservableProperty]
    private string _rangeStatus = string.Empty;

    partial void OnShowRangeRingChanged(bool value)
    {
        UpdateRangeStatus();
        MapDataChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Works the record out again from every saved flight log, including flights cleared from the
    /// map. Replays are never logged, so they never count.
    /// </summary>
    private async Task RebuildRangeAsync(TimeSpan delay)
    {
        var version = Interlocked.Increment(ref _rangeVersion);
        if (delay > TimeSpan.Zero)
        {
            // Latitude and longitude change one after the other while the station is edited.
            await Task.Delay(delay);
            if (version != Volatile.Read(ref _rangeVersion))
            {
                return;
            }
        }

        if (!HasReceiverLocation)
        {
            _range = null;
            UpdateRangeStatus();
            MapDataChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        var range = new ReceptionRange(ReceiverLatitude, ReceiverLongitude);
        try
        {
            await Task.Run(() => range.ConsiderAll(FlightHistory.Load(notBefore: null)));
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not read saved flights for the reception range");
        }

        if (version != Volatile.Read(ref _rangeVersion))
        {
            return;
        }

        // Frames heard while the logs were read are in the tracks too.
        foreach (var track in _tracks.Tracks.Where(track => !track.IsReplay))
        {
            foreach (var point in track.Snapshot())
            {
                range.Consider(track.SerialNumber, point.Latitude, point.Longitude, point.AltitudeMeters, point.Timestamp);
            }
        }

        _range = range;
        UpdateRangeStatus();
        MapDataChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateRangeStatus()
    {
        if (!ShowRangeRing)
        {
            RangeStatus = string.Empty;
            return;
        }

        if (!HasReceiverLocation)
        {
            RangeStatus = "Set your station's position in Settings to see it.";
            return;
        }

        var units = DisplayPreferences.Current;
        RangeStatus = _range?.Best is { } best
            ? $"Farthest: {units.Format(Quantity.Distance, best.DistanceMeters)}, {best.SerialNumber} on " +
              $"{best.Timestamp.LocalDateTime:d MMM yyyy}"
            : "No sonde received from this station yet.";
    }

    [RelayCommand]
    private void ClearTracks()
    {
        if (Flights.Count == 0)
        {
            return;
        }

        var answer = System.Windows.MessageBox.Show(
            $"Clear all {Flights.Count} flight(s) from the map?\n\n" +
            "This can't be undone here. The flight logs stay on disk, but flights from before now " +
            "won't be shown again, even after a restart. A sonde still being received starts a new track.",
            "Clear flights",
            System.Windows.MessageBoxButton.OKCancel,
            System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.Cancel);
        if (answer != System.Windows.MessageBoxResult.OK)
        {
            return;
        }

        _tracks.Clear();
        Flights.Clear();
        _pinnedTrack = null;
        SelectAutomatically(null);
        _nextColor = 0;

        // Remembered, so the logs from before now are not reloaded on the next start.
        ClearedAt = DateTimeOffset.UtcNow;
        OnPropertyChanged(nameof(ClearedAt));
        Summary = "Cleared. Saved flight logs are kept on disk.";
        Phase = "-";
        MapDataChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Default location for exported flights.</summary>
    public static string ExportDirectory => FlightHistory.Directory;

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
            // Local time, as everywhere on screen; the file itself records times in UTC.
            FileName = $"{track.SerialNumber}_{track.FirstSeen.LocalDateTime:yyyyMMdd-HHmm}.{extension}",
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

    partial void OnSelectedFlightChanged(FlightEntry? value)
    {
        if (!_selectingAutomatically && value is not null)
        {
            _pinnedTrack = value.Track;
        }

        RefreshSummary();
        MapDataChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Selects a flight for the user, without it counting as their own choice.</summary>
    private void SelectAutomatically(FlightEntry? entry)
    {
        _selectingAutomatically = true;
        try
        {
            SelectedFlight = entry;
        }
        finally
        {
            _selectingAutomatically = false;
        }
    }

    // These change what is drawn now, not when the next frame arrives.
    partial void OnShowTrackChanged(bool value) => MapDataChanged?.Invoke(this, EventArgs.Empty);

    partial void OnShowPredictionChanged(bool value)
    {
        RefreshSummary();
        MapDataChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnFollowTargetChanged(bool value)
    {
        if (!value)
        {
            // Redraw so the map forgets what it last centred on; turning Follow back on then
            // centres straight away.
            MapDataChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        // Turning Follow on hands the choice back: move to the flight being heard now.
        _pinnedTrack = null;
        var live = Flights
            .Where(entry => !entry.IsSaved && entry.Track.Phase != FlightPhase.Landed)
            .MaxBy(entry => entry.Track.LastSeen);
        if (live is not null && !ReferenceEquals(live, SelectedFlight))
        {
            SelectAutomatically(live);
        }
        else
        {
            MapDataChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnShowChaseVehiclesChanged(bool value)
    {
        _chaseFeed.SetEnabled(value);
        if (value)
        {
            ChaseStatus = "Asking SondeHub for chase vehicles...";
            return;
        }

        _chaseTracker.Clear();
        _lastChaseFetch = null;
        ChaseVehicles = [];
        ChaseStatus = string.Empty;
        MapDataChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnChaseVehiclesFetched(object? sender, ChaseVehicleFetch fetch) =>
        App.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (!ShowChaseVehicles)
            {
                return;
            }

            _lastChaseFetch = fetch;
            if (fetch.Vehicles is { } vehicles)
            {
                _chaseTracker.Update(vehicles);
            }

            RefreshChaseVehicles();
        });

    /// <summary>Where to look for chase cars: the station, and the sondes on the map now.</summary>
    private IEnumerable<ChaseSearchPoint> ChaseSearchPoints()
    {
        if (HasReceiverLocation)
        {
            yield return new ChaseSearchPoint(ReceiverLatitude, ReceiverLongitude);
        }

        // Sondes heard in this session, and the one chosen; not every reloaded old flight.
        foreach (var entry in Flights.Where(entry => !entry.IsSaved || ReferenceEquals(entry, SelectedFlight)))
        {
            if (entry.Track.Latest is { } latest)
            {
                yield return new ChaseSearchPoint(latest.Latitude, latest.Longitude);
            }

            if (ReferenceEquals(entry, SelectedFlight) && Prediction is { } prediction)
            {
                yield return new ChaseSearchPoint(prediction.Latitude, prediction.Longitude);
            }
        }
    }

    private void RefreshChaseVehicles()
    {
        var now = DateTimeOffset.UtcNow;
        _chaseTracker.Expire(now);
        var points = ChaseSearchPoints().ToList();
        var near = _chaseTracker.Near(points, now);
        var changed = !near.SequenceEqual(ChaseVehicles);
        ChaseVehicles = near;

        var fetch = _lastChaseFetch;
        var units = DisplayPreferences.Current;
        var radius = $"{Units.Convert(Quantity.Distance, _chaseTracker.RadiusMeters, units.UnitSystem):F0} {units.DistanceUnit}";
        ChaseStatus = fetch switch
        {
            null => "Asking SondeHub for chase vehicles...",
            _ when points.Count == 0 => "No station position or sonde to look for chase vehicles around.",
            { Succeeded: false } => $"Chase vehicles: {fetch.Error}. Trying again in {ChaseVehicleFeed.PollInterval.TotalSeconds:F0} s.",
            _ when near.Count == 0 => $"No chase vehicles within {radius}.",
            _ => $"{near.Count} chase vehicle(s) within {radius}.",
        };

        if (changed)
        {
            MapDataChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnShowAllFlightsChanged(bool value) => MapDataChanged?.Invoke(this, EventArgs.Empty);

    partial void OnShowReceivedPointsChanged(bool value) => MapDataChanged?.Invoke(this, EventArgs.Empty);

    private FlightEntry? EntryFor(FlightTrack track) =>
        Flights.FirstOrDefault(entry => ReferenceEquals(entry.Track, track));

    private void OnTracksRestored(object? sender, IReadOnlyList<FlightTrack> tracks) =>
        App.Current?.Dispatcher.InvokeAsync(() =>
        {
            // Saved flights go ahead of anything already heard in this session, oldest first.
            var entries = tracks
                .OrderBy(track => track.FirstSeen)
                .Select(track => new FlightEntry(track, _nextColor++, isSaved: true))
                .ToList();
            for (var i = 0; i < entries.Count; i++)
            {
                Flights.Insert(i, entries[i]);
            }

            // Show the most recent saved flight until a live one turns up.
            if (SelectedFlight is null && entries.Count > 0)
            {
                SelectAutomatically(entries[^1]);
            }

            MapDataChanged?.Invoke(this, EventArgs.Empty);
        });

    private void OnTrackAdded(object? sender, FlightTrack track) =>
        App.Current?.Dispatcher.InvokeAsync(() =>
        {
            var entry = new FlightEntry(track, _nextColor++, isSaved: false);
            Flights.Add(entry);
            if (ShouldSwitchTo(track))
            {
                SelectAutomatically(entry);
            }
        });

    private void OnTrackUpdated(object? sender, TrackUpdatedEventArgs e)
    {
        if (_range?.Consider(e.Telemetry) == true)
        {
            App.Current?.Dispatcher.InvokeAsync(() =>
            {
                UpdateRangeStatus();
                MapDataChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        if (ReferenceEquals(SelectedTrack, e.Track))
        {
            _dirty = true;
            return;
        }

        // Another flight's trace is on the map too.
        if (ShowAllFlights)
        {
            _dirty = true;
        }

        // Follow whichever flight is currently reporting: with Follow on, move off a flight that
        // has landed or gone quiet, rather than staying on the first sonde ever heard.
        App.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (ShouldSwitchTo(e.Track) && EntryFor(e.Track) is { } entry)
            {
                SelectAutomatically(entry);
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

        if (!FollowTarget || ReferenceEquals(current, candidate) || ReferenceEquals(current, _pinnedTrack))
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
            _predictedTrack = null;
            PredictionSummary = "No landing prediction yet.";
            return;
        }

        var latest = track.Latest;
        var units = DisplayPreferences.Current;
        var look = units.LookAnglesTo(latest.Latitude, latest.Longitude, latest.AltitudeMeters);
        Summary =
            $"{track.SerialNumber}  |  {units.Format(Quantity.Altitude, latest.AltitudeMeters)}  |  " +
            $"{units.Format(Quantity.ClimbRate, latest.VerticalVelocity)}  |  {track.PointCount} points" +
            (DateTimeOffset.UtcNow - track.LastSeen > FollowStaleAfter
                ? $"  |  last heard {track.LastSeen.LocalDateTime:yyyy-MM-dd HH:mm}"
                : string.Empty) +
            (track.BurstAltitudeMeters is { } burst ? $"  |  burst {units.Format(Quantity.Altitude, burst)}" : string.Empty) +
            (look is { } angles
                ? $"{Environment.NewLine}From station: az {angles.AzimuthDegrees:F0}°  el {angles.ElevationDegrees:F1}°  " +
                  $"{units.Format(Quantity.Distance, angles.GroundDistanceMeters)}"
                : string.Empty);

        Phase = track.Phase.ToString();
        RefreshPrediction(track);
    }

    /// <summary>Where the landing spot is from the receiving station, for planning a recovery.</summary>
    private static string LandingFromStation(LandingPrediction prediction)
    {
        var units = DisplayPreferences.Current;
        return units.LookAnglesTo(prediction.Latitude, prediction.Longitude, 0) is { } look
            ? $", {units.Format(Quantity.Distance, look.GroundDistanceMeters)} at {look.AzimuthDegrees:F0}° from the station"
            : string.Empty;
    }

    private void RefreshPrediction(FlightTrack track)
    {
        _predictedTrack = track;
        if (!ShowPrediction || track.Phase == FlightPhase.Landed)
        {
            Prediction = null;
        }
        else
        {
            try
            {
                Prediction = _predictor.Predict(track);
            }
            catch (Exception)
            {
                Prediction = null;
            }
        }

        FormatPrediction();
    }

    private FlightTrack? _predictedTrack;

    /// <summary>
    /// Words the prediction. The time left is worked out from the clock now, not from the last
    /// frame, so it keeps counting down while no frames arrive.
    /// </summary>
    private void FormatPrediction()
    {
        var track = _predictedTrack;
        if (track?.Latest is not { } latest)
        {
            return;
        }

        var units = DisplayPreferences.Current;
        if (track.Phase == FlightPhase.Landed)
        {
            PredictionSummary =
                $"Landed near {latest.Latitude:F4}, {latest.Longitude:F4}, last heard " +
                $"{track.LastSeen.LocalDateTime:HH:mm}" +
                (units.LookAnglesTo(latest.Latitude, latest.Longitude, 0) is { } look
                    ? $"  |  {units.Format(Quantity.Distance, look.GroundDistanceMeters)} at {look.AzimuthDegrees:F0}° from the station"
                    : string.Empty);
            return;
        }

        if (!ShowPrediction)
        {
            PredictionSummary = "Prediction disabled.";
            return;
        }

        if (Prediction is not { } prediction)
        {
            PredictionSummary = "Not enough of the flight heard yet to predict a landing.";
            return;
        }

        var qualifier = prediction.IsDescending
            ? "Landing"
            : $"If it bursts at {units.Format(Quantity.Altitude, _predictor.Options.AssumedBurstAltitudeMeters)}, landing";

        // Counted from when the last frame arrived, not from the sonde's own clock: a replayed
        // recording carries the time it was made, and the PC clock may differ from GPS time.
        var age = DateTimeOffset.UtcNow - track.LastSeen;
        var remaining = prediction.TimeRemaining - age;
        var landing = DateTimeOffset.Now + remaining;
        var clock = landing.Date == DateTimeOffset.Now.Date
            ? $"{landing:HH:mm}"
            : $"{landing:yyyy-MM-dd HH:mm}";
        var when = remaining > TimeSpan.Zero
            ? $"at about {clock} (in {FormatDuration(remaining)})"
            : $"due at {clock}, already passed";

        // Out of date once the sonde has gone quiet: say how old the data is.
        var staleness = age > FollowStaleAfter
            ? $"  |  from data {FormatDuration(age)} old"
            : string.Empty;

        PredictionSummary =
            $"{qualifier} near {prediction.Latitude:F4}, {prediction.Longitude:F4}  |  " +
            $"{units.Format(Quantity.Distance, prediction.DistanceFromCurrentMeters)} " +
            $"bearing {prediction.BearingFromCurrentDegrees:F0}° from the sonde" +
            LandingFromStation(prediction) + "  |  " + when + staleness;
    }

    private static string FormatDuration(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes:D2} min"
        : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} min {span.Seconds:D2} s"
        : $"{span.Seconds} s";
}

/// <summary>The tiles drawn under everything else on the map.</summary>
public enum BaseMap
{
    /// <summary>OpenStreetMap: roads, towns and place names.</summary>
    Map,

    /// <summary>Sentinel-2 cloud-free satellite imagery.</summary>
    Aerial,
}

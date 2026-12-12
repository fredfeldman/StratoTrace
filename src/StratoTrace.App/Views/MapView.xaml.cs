using System.IO;
using System.Windows;
using BruTile.Cache;
using BruTile.Predefined;
using BruTile.Web;
using System.Windows.Controls;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Projections;
using Mapsui.Styles;
using Mapsui.Tiling;
using Mapsui.Tiling.Layers;
using NetTopologySuite.Geometries;
using StratoTrace.App.Services;
using StratoTrace.App.ViewModels;
using StratoTrace.Core;
using ScottPlot.Plottables;

namespace StratoTrace.App.Views;

public partial class MapView : UserControl
{
    private const string TrackLayerName = "track";
    private const string PositionLayerName = "position";
    private const string ReceiverLayerName = "receiver";
    private const string LaunchSiteLayerName = "launch-sites";
    private const string PredictionLayerName = "prediction";
    private const string ReceivedPointsLayerName = "received-points";
    private const string ChaseLayerName = "chase-vehicles";
    private const string RangeLayerName = "range-ring";

    private static readonly Color RangeColor = Color.FromArgb(220, 30, 140, 80);

    /// <summary>
    /// A pale edge drawn under lines, so dark track colours still stand out on aerial imagery.
    /// On the street map it just looks like a thin border.
    /// </summary>
    private static Pen Casing(int alpha = 170, double width = 1) => new(Color.FromArgb(alpha, 255, 255, 255), width);

    /// <summary>A small car seen from the side, so chase vehicles don't look like sondes or stations.</summary>
    private const string CarSvg =
        "svg-content://<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"34\" height=\"22\" viewBox=\"0 0 34 22\">" +
        "<path d=\"M3 15 L3 11 Q3 9 5 9 L9 9 L12 4 Q13 3 15 3 L23 3 Q25 3 26 4 L29 9 Q32 9 32 12 L32 15 Q32 16 31 16 L3 16 Z\" " +
        "fill=\"#B0249C\" stroke=\"white\" stroke-width=\"1.5\" stroke-linejoin=\"round\"/>" +
        "<path d=\"M13 9 L15 5 L19 5 L19 9 Z M21 9 L21 5 L24 5 L26.5 9 Z\" fill=\"#D8F0FF\"/>" +
        "<circle cx=\"9\" cy=\"16\" r=\"3.5\" fill=\"#222\" stroke=\"white\" stroke-width=\"1.5\"/>" +
        "<circle cx=\"26\" cy=\"16\" r=\"3.5\" fill=\"#222\" stroke=\"white\" stroke-width=\"1.5\"/>" +
        "</svg>";

    private static readonly ImageStyle CarStyle = new() { Image = CarSvg, SymbolScale = 1.0 };

    /// <summary>A weather balloon with the sonde hanging below it, for the sonde's latest position.</summary>
    private const string BalloonSvg =
        "svg-content://<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"28\" height=\"46\" viewBox=\"0 0 28 46\">" +
        "<path d=\"M14 2 C21.5 2 26 7.5 26 14 C26 21 19.5 26.5 15.5 28.5 L12.5 28.5 C8.5 26.5 2 21 2 14 C2 7.5 6.5 2 14 2 Z\" " +
        "fill=\"#E53935\" stroke=\"white\" stroke-width=\"1.5\" stroke-linejoin=\"round\"/>" +
        "<ellipse cx=\"9.5\" cy=\"9.5\" rx=\"2.5\" ry=\"4\" fill=\"white\" fill-opacity=\"0.45\" transform=\"rotate(25 9.5 9.5)\"/>" +
        "<path d=\"M12.5 28.5 L15.5 28.5 L14.8 31 L13.2 31 Z\" fill=\"#B71C1C\"/>" +
        "<path d=\"M14 31 Q12 35 14 38\" fill=\"none\" stroke=\"white\" stroke-opacity=\"0.8\" stroke-width=\"3\"/>" +
        "<path d=\"M14 31 Q12 35 14 38\" fill=\"none\" stroke=\"#333\" stroke-width=\"1.2\"/>" +
        "<rect x=\"10\" y=\"38\" width=\"8\" height=\"7\" rx=\"1\" fill=\"#F5F5F5\" stroke=\"#333\" stroke-width=\"1.2\"/>" +
        "</svg>";

    // The sonde hangs at the bottom of the image, so lift the image to put the sonde on the position.
    private static readonly ImageStyle BalloonStyle = new()
    {
        Image = BalloonSvg,
        SymbolScale = 1.0,
        RelativeOffset = new RelativeOffset(0, 0.42),
    };

    /// <summary>An open parachute with the sonde below it, for a sonde coming down after burst.</summary>
    private const string ParachuteSvg =
        "svg-content://<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"34\" height=\"40\" viewBox=\"0 0 34 40\">" +
        "<path d=\"M2 15 C2 6 9 2 17 2 C25 2 32 6 32 15 Q28.25 12.5 24.5 15 Q20.75 12.5 17 15 Q13.25 12.5 9.5 15 Q5.75 12.5 2 15 Z\" " +
        "fill=\"#FB8C00\" stroke=\"white\" stroke-width=\"1.5\" stroke-linejoin=\"round\"/>" +
        "<path d=\"M17 3 L17 14 M10 4.5 Q9 9 9.5 14 M24 4.5 Q25 9 24.5 14\" fill=\"none\" stroke=\"white\" stroke-opacity=\"0.6\" stroke-width=\"1\"/>" +
        "<path d=\"M2.5 15 L15 32 M9.5 15 L15.5 32 M24.5 15 L18.5 32 M31.5 15 L19 32\" fill=\"none\" stroke=\"white\" stroke-opacity=\"0.7\" stroke-width=\"2.6\"/>" +
        "<path d=\"M2.5 15 L15 32 M9.5 15 L15.5 32 M24.5 15 L18.5 32 M31.5 15 L19 32\" fill=\"none\" stroke=\"#333\" stroke-width=\"1\"/>" +
        "<rect x=\"13\" y=\"32\" width=\"8\" height=\"7\" rx=\"1\" fill=\"#F5F5F5\" stroke=\"#333\" stroke-width=\"1.2\"/>" +
        "</svg>";

    private static readonly ImageStyle ParachuteStyle = new()
    {
        Image = ParachuteSvg,
        SymbolScale = 1.0,
        RelativeOffset = new RelativeOffset(0, 0.41),
    };

    /// <summary>The sonde on the ground with its parachute collapsed beside it.</summary>
    private const string LandedSvg =
        "svg-content://<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"34\" height=\"20\" viewBox=\"0 0 34 20\">" +
        "<path d=\"M1 18 L33 18\" stroke=\"white\" stroke-opacity=\"0.8\" stroke-width=\"4\" stroke-linecap=\"round\"/>" +
        "<path d=\"M1 18 L33 18\" stroke=\"#5D4037\" stroke-width=\"2\" stroke-linecap=\"round\"/>" +
        "<path d=\"M17 17 C19 9 25 5 31 8 C33 9 33 13 31 15 Q27 13 25 17 Z\" fill=\"#FB8C00\" stroke=\"white\" stroke-width=\"1.3\" stroke-linejoin=\"round\"/>" +
        "<path d=\"M13 13 Q16 11 20 13\" fill=\"none\" stroke=\"#333\" stroke-width=\"1\"/>" +
        "<rect x=\"6\" y=\"9\" width=\"9\" height=\"8\" rx=\"1\" fill=\"#F5F5F5\" stroke=\"#333\" stroke-width=\"1.2\"/>" +
        "</svg>";

    private static readonly ImageStyle LandedStyle = new()
    {
        Image = LandedSvg,
        SymbolScale = 1.0,
        RelativeOffset = new RelativeOffset(0, 0.4),
    };

    /// <summary>A balloon while it rises, a parachute once it has burst, the sonde on the ground once landed.</summary>
    private static ImageStyle PositionStyleFor(FlightPhase phase) => phase switch
    {
        FlightPhase.Burst or FlightPhase.Descent => ParachuteStyle,
        FlightPhase.Landed => LandedStyle,
        _ => BalloonStyle,
    };

    /// <summary>The map features of one flight, extended as frames arrive instead of rebuilt.</summary>
    private sealed class Trace
    {
        public bool Selected { get; set; }

        public int PointCount { get; set; }

        public List<IFeature> Dots { get; } = [];

        public IFeature? Line { get; set; }

        public IStyle? DotStyle { get; set; }
    }

    private readonly Dictionary<FlightTrack, Trace> _traces = new(ReferenceEqualityComparer.Instance);

    private MapViewModel? _viewModel;
    private SignalXY? _altitudeSignal;
    private MemoryLayer? _trackLayer;
    private MemoryLayer? _receivedPointsLayer;
    private MemoryLayer? _positionLayer;
    private MemoryLayer? _receiverLayer;
    private MemoryLayer? _rangeLayer;
    private MemoryLayer? _launchSiteLayer;
    private MemoryLayer? _predictionLayer;
    private MemoryLayer? _landingLayer;
    private MemoryLayer? _chaseLayer;
    private FlightTrack? _centredTrack;
    private int _centredPointCount;

    public MapView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
        Loaded += OnLoaded;
    }

    private void BuildMap()
    {
        AltitudePlot.Plot.Clear();
        AltitudePlot.Plot.Axes.DateTimeTicksBottom();
        AltitudePlot.Plot.YLabel($"Altitude ({DisplayPreferences.Current.AltitudeUnit})");
        AltitudePlot.Plot.HideGrid();
        AltitudePlot.Refresh();

        if (Map.Map.Layers.Count > 0)
        {
            return;
        }

        Map.Map.Layers.Add(BaseLayerFor(_viewModel?.BaseMap ?? BaseMap.Map));

        // Each flight carries its own colour, so these layers style per feature.
        _trackLayer = new MemoryLayer(TrackLayerName) { Style = null };
        _receivedPointsLayer = new MemoryLayer(ReceivedPointsLayerName) { Style = null };

        // Styled per feature: the marker follows the flight's phase.
        _positionLayer = new MemoryLayer(PositionLayerName) { Style = null };

        // The ring and its label are styled per feature.
        _rangeLayer = new MemoryLayer(RangeLayerName) { Style = null };

        _receiverLayer = new MemoryLayer(ReceiverLayerName)
        {
            Style = new SymbolStyle
            {
                SymbolScale = 0.75,
                Fill = new Brush(Color.FromArgb(255, 40, 180, 100)),
                Outline = new Pen(Color.White, 2),
            },
        };

        _launchSiteLayer = new MemoryLayer(LaunchSiteLayerName)
        {
            Style = new SymbolStyle
            {
                SymbolScale = 0.45,
                Fill = new Brush(Color.FromArgb(210, 120, 120, 120)),
                Outline = new Pen(Color.White, 1.5),
            },
        };

        _predictionLayer = new MemoryLayer(PredictionLayerName)
        {
            Style = new VectorStyle
            {
                Line = new Pen(Color.FromArgb(200, 240, 160, 20), 2) { PenStyle = PenStyle.Dash },
                Outline = Casing(alpha: 130),
            },
        };

        _landingLayer = new MemoryLayer("landing")
        {
            Style = new SymbolStyle
            {
                SymbolScale = 0.7,
                Fill = new Brush(Color.FromArgb(255, 240, 160, 20)),
                Outline = new Pen(Color.Black, 2),
            },
        };

        // Each car has its own label, so the layer styles per feature.
        _chaseLayer = new MemoryLayer(ChaseLayerName) { Style = null };

        Map.Map.Layers.Add(_rangeLayer);
        Map.Map.Layers.Add(_trackLayer);
        Map.Map.Layers.Add(_receivedPointsLayer);
        Map.Map.Layers.Add(_predictionLayer);
        Map.Map.Layers.Add(_landingLayer);
        Map.Map.Layers.Add(_receiverLayer);
        Map.Map.Layers.Add(_launchSiteLayer);
        Map.Map.Layers.Add(_chaseLayer);
        Map.Map.Layers.Add(_positionLayer);

        // Start on the station, so the map opens on the user's own area; Europe without one.
        if (_viewModel is { HasReceiverLocation: true } viewModel)
        {
            var (sx, sy) = SphericalMercator.FromLonLat(viewModel.ReceiverLongitude, viewModel.ReceiverLatitude);
            Map.Map.Navigator.CenterOnAndZoomTo(new MPoint(sx, sy), 300);
        }
        else
        {
            var (x, y) = SphericalMercator.FromLonLat(5, 50);
            Map.Map.Navigator.CenterOnAndZoomTo(new MPoint(x, y), 5000);
        }
    }

    private static readonly TimeSpan TileCacheAge = TimeSpan.FromDays(60);

    /// <summary>Where street map tiles are kept, so places already seen still show without internet.</summary>
    public static string TileCacheDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StratoTrace", "tiles");

    /// <summary>Where aerial tiles are kept: a folder of their own, so the two kinds never mix.</summary>
    public static string AerialTileCacheDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StratoTrace", "tiles-aerial");

    private TileLayer? _streetLayer;
    private TileLayer? _aerialLayer;

    /// <summary>The tile layer for a base map, made the first time it is wanted and then reused.</summary>
    private TileLayer BaseLayerFor(BaseMap baseMap) => baseMap == BaseMap.Aerial
        ? _aerialLayer ??= CreateAerialLayer()
        : _streetLayer ??= CreateStreetLayer();

    /// <summary>
    /// OpenStreetMap tiles, kept on disk. Chasing a sonde often means no signal; any area viewed
    /// before (at home, say) is then still drawn from the cache.
    /// </summary>
    private static TileLayer CreateStreetLayer()
    {
        var source = new HttpTileSource(
            new GlobalSphericalMercator(),
            "https://tile.openstreetmap.org/{z}/{x}/{y}.png",
            name: "OpenStreetMap",
            persistentCache: new FileCache(TileCacheDirectory, "png", TileCacheAge),
            attribution: new BruTile.Attribution("© OpenStreetMap contributors", "https://www.openstreetmap.org/copyright"),
            configureHttpRequestMessage: request => request.Headers.TryAddWithoutValidation("User-Agent", "StratoTrace"));
        return new TileLayer(source) { Name = "OpenStreetMap" };
    }

    /// <summary>
    /// EOxCloudless: a cloud-free Sentinel-2 mosaic by EOX, free for non-commercial use under
    /// CC BY-NC-SA 4.0 with the credit below shown on the map. It needs no key and may be kept.
    /// The imagery is 10 m per pixel, which zoom 15 already shows in full, so closer views
    /// enlarge cached tiles instead of downloading more.
    /// </summary>
    private static TileLayer CreateAerialLayer()
    {
        var source = new HttpTileSource(
            new GlobalSphericalMercator("jpg", BruTile.YAxis.OSM, minZoomLevel: 0, maxZoomLevel: 15),
            "https://tiles.maps.eox.at/wmts/1.0.0/s2cloudless-2025_3857/default/g/{z}/{y}/{x}.jpg",
            name: "EOxCloudless",
            persistentCache: new FileCache(AerialTileCacheDirectory, "jpg", TileCacheAge),
            attribution: new BruTile.Attribution(
                "EOxCloudless https://cloudless.eox.at by EOX IT Services GmbH (Contains modified Copernicus Sentinel data 2025)",
                "https://cloudless.eox.at"),
            configureHttpRequestMessage: request => request.Headers.TryAddWithoutValidation("User-Agent", "StratoTrace"));
        return new TileLayer(source) { Name = "EOxCloudless" };
    }

    /// <summary>Puts the chosen base map under the overlays, in place of the other one.</summary>
    private void ShowBaseMap(BaseMap baseMap)
    {
        if (Map.Map.Layers.Count == 0)
        {
            return;
        }

        var wanted = BaseLayerFor(baseMap);
        var current = Map.Map.Layers.FirstOrDefault(layer => layer is TileLayer);
        if (ReferenceEquals(current, wanted))
        {
            return;
        }

        if (current is not null)
        {
            Map.Map.Layers.Remove(current);
        }

        Map.Map.Layers.Insert(0, wanted);
        Map.Refresh();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Detach();
        Attach(e.NewValue as MapViewModel);
    }

    private void Attach(MapViewModel? viewModel)
    {
        _viewModel = viewModel;
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.MapDataChanged += OnMapDataChanged;
        _viewModel.ZoomRequested += OnZoomRequested;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ShowBaseMap(_viewModel.BaseMap);
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MapViewModel.BaseMap) && _viewModel is not null)
        {
            ShowBaseMap(_viewModel.BaseMap);
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // A TabControl unloads the view when its tab is left and loads it again on return, while
        // DataContext stays the same and DataContextChanged does not fire: re-attach here.
        if (_viewModel is null)
        {
            Attach(DataContext as MapViewModel);
        }

        BuildMap();
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            await _viewModel.LoadLaunchSitesAsync();
        }
        catch (Exception ex)
        {
            // The catalogue may be unavailable (database initialisation can fail); the map still works.
            Serilog.Log.Warning(ex, "Could not load launch sites");
        }

        Redraw();
    }

    private void OnMapDataChanged(object? sender, EventArgs e) => Redraw();

    private void OnZoomRequested(object? sender, EventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        // With every flight drawn, fit them all; otherwise just the selected one.
        var tracks = _viewModel.ShowAllFlights
            ? _viewModel.Flights.Select(entry => entry.Track)
            : _viewModel.SelectedTrack is { } selected ? [selected] : [];
        var points = tracks.SelectMany(track => track.Snapshot()).ToList();
        if (points.Count == 0)
        {
            return;
        }

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        foreach (var point in points)
        {
            var (x, y) = SphericalMercator.FromLonLat(point.Longitude, point.Latitude);
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        // Pad so the track is not flush against the viewport edge.
        var padX = Math.Max((maxX - minX) * 0.1, 500);
        var padY = Math.Max((maxY - minY) * 0.1, 500);

        Map.Map.Navigator.ZoomToBox(new MRect(minX - padX, minY - padY, maxX + padX, maxY + padY));
        Map.Refresh();
    }

    private void Redraw()
    {
        if (_viewModel is null || _trackLayer is null || _positionLayer is null
            || _receiverLayer is null || _launchSiteLayer is null || _receivedPointsLayer is null)
        {
            return;
        }

        _launchSiteLayer.Features = [
            .. _viewModel.LaunchSites
                .Where(site => Math.Abs(site.Latitude) <= 90 && Math.Abs(site.Longitude) <= 180)
                .Select(site =>
                {
                    var (x, y) = SphericalMercator.FromLonLat(site.Longitude, site.Latitude);
                    return (IFeature)new PointFeature(new MPoint(x, y));
                })];

        if (_viewModel.HasReceiverLocation)
        {
            var (rx, ry) = SphericalMercator.FromLonLat(
                _viewModel.ReceiverLongitude, _viewModel.ReceiverLatitude);
            _receiverLayer.Features = [new PointFeature(new MPoint(rx, ry))];
        }
        else
        {
            _receiverLayer.Features = [];
        }

        DrawTraces();
        DrawChaseVehicles();
        DrawRangeRing();

        var track = _viewModel.SelectedTrack;
        var points = track?.Snapshot();

        if (points is null or { Count: 0 })
        {
            _positionLayer.Features = [];
            AltitudePlot.Plot.Clear();
            AltitudePlot.Plot.Axes.DateTimeTicksBottom();
            AltitudePlot.Plot.YLabel($"Altitude ({DisplayPreferences.Current.AltitudeUnit})");
            AltitudePlot.Plot.HideGrid();
            AltitudePlot.Refresh();
            Map.Refresh();
            return;
        }

        var times = points.Select(point => point.Timestamp.LocalDateTime.ToOADate()).ToArray();
        var unitSystem = DisplayPreferences.Current.UnitSystem;
        var altitudes = points.Select(point => Units.Convert(Quantity.Altitude, point.AltitudeMeters, unitSystem)).ToArray();
        AltitudePlot.Plot.Clear();
        _altitudeSignal = AltitudePlot.Plot.Add.SignalXY(times, altitudes);
        _altitudeSignal.LineWidth = 2;
        AltitudePlot.Plot.Axes.DateTimeTicksBottom();
        AltitudePlot.Plot.YLabel($"Altitude ({DisplayPreferences.Current.AltitudeUnit})");
        AltitudePlot.Plot.HideGrid();
        AltitudePlot.Refresh();

        var last = points[^1];
        var (px, py) = SphericalMercator.FromLonLat(last.Longitude, last.Latitude);
        var position = new PointFeature(new MPoint(px, py));
        position.Styles.Add(PositionStyleFor(track!.Phase));
        _positionLayer.Features = [position];

        DrawPrediction();

        // Only when the sonde has moved or another flight is chosen, so panning the map between
        // frames is not undone by a redraw for something else.
        if (_viewModel.FollowTarget
            && (!ReferenceEquals(track, _centredTrack) || _centredPointCount != points.Count))
        {
            Map.Map.Navigator.CenterOn(new MPoint(px, py));
            _centredTrack = track;
            _centredPointCount = points.Count;
        }
        else if (!_viewModel.FollowTarget)
        {
            // Turning Follow back on then centres straight away.
            _centredTrack = null;
        }

        Map.Refresh();
    }

    /// <summary>
    /// Draws where each flight was when its frames were received: a line through the positions
    /// and, optionally, a dot at each one. The selected flight is drawn last, on top and bolder.
    /// </summary>
    private void DrawTraces()
    {
        if (_viewModel is null || _trackLayer is null || _receivedPointsLayer is null)
        {
            return;
        }

        var selected = _viewModel.SelectedFlight;
        var visible = _viewModel.ShowAllFlights
            ? _viewModel.Flights.Where(entry => !ReferenceEquals(entry, selected)).ToList()
            : [];
        if (selected is not null)
        {
            visible.Add(selected);
        }

        var lines = new List<IFeature>();
        var dots = new List<IFeature>();
        foreach (var entry in visible)
        {
            var trace = UpdateTrace(entry, ReferenceEquals(entry, selected));
            if (_viewModel.ShowTrack && trace.Line is not null)
            {
                lines.Add(trace.Line);
            }

            if (_viewModel.ShowReceivedPoints)
            {
                dots.AddRange(trace.Dots);
            }
        }

        // Forget flights that have been cleared.
        foreach (var gone in _traces.Keys.Where(track => _viewModel.Flights.All(entry => entry.Track != track)).ToList())
        {
            _traces.Remove(gone);
        }

        _trackLayer.Features = lines;
        _receivedPointsLayer.Features = dots;
    }

    private Trace UpdateTrace(FlightEntry entry, bool isSelected)
    {
        if (!_traces.TryGetValue(entry.Track, out var trace) || trace.Selected != isSelected)
        {
            trace = new Trace { Selected = isSelected };
            _traces[entry.Track] = trace;
        }

        if (trace.PointCount == entry.Track.PointCount && trace.PointCount > 0)
        {
            return trace;
        }

        var color = entry.Color;
        trace.DotStyle ??= new SymbolStyle
        {
            SymbolScale = isSelected ? 0.22 : 0.16,
            Fill = new Brush(Color.FromArgb(isSelected ? 255 : 200, color.R, color.G, color.B)),
            Outline = new Pen(Color.FromArgb(isSelected ? 230 : 150, 255, 255, 255), 1),
        };

        var points = entry.Track.Snapshot();
        for (var i = trace.PointCount; i < points.Count; i++)
        {
            var (x, y) = SphericalMercator.FromLonLat(points[i].Longitude, points[i].Latitude);
            var dot = new PointFeature(new MPoint(x, y));
            dot.Styles.Add(trace.DotStyle);
            trace.Dots.Add(dot);
        }

        trace.PointCount = points.Count;

        if (points.Count >= 2)
        {
            var coordinates = new Coordinate[points.Count];
            for (var i = 0; i < points.Count; i++)
            {
                var (x, y) = SphericalMercator.FromLonLat(points[i].Longitude, points[i].Latitude);
                coordinates[i] = new Coordinate(x, y);
            }

            var line = new GeometryFeature { Geometry = new LineString(coordinates) };
            line.Styles.Add(new VectorStyle
            {
                Line = new Pen(
                    Color.FromArgb(isSelected ? 220 : 150, color.R, color.G, color.B),
                    isSelected ? 3 : 2),
                Outline = Casing(alpha: isSelected ? 190 : 110),
            });
            trace.Line = line;
        }

        return trace;
    }

    /// <summary>A ring around the station at the farthest reception, labelled at its northern point.</summary>
    private void DrawRangeRing()
    {
        if (_viewModel is null || _rangeLayer is null)
        {
            return;
        }

        if (!_viewModel.ShowRangeRing || !_viewModel.HasReceiverLocation || _viewModel.RangeRecord is not { } best)
        {
            _rangeLayer.Features = [];
            return;
        }

        var circle = ReceptionRange.Circle(_viewModel.ReceiverLatitude, _viewModel.ReceiverLongitude, best.DistanceMeters);
        var coordinates = circle
            .Select(point =>
            {
                var (x, y) = SphericalMercator.FromLonLat(point.Longitude, point.Latitude);
                return new Coordinate(x, y);
            })
            .ToArray();

        var ring = new GeometryFeature { Geometry = new LineString(coordinates) };
        ring.Styles.Add(new VectorStyle
        {
            Line = new Pen(RangeColor, 2) { PenStyle = PenStyle.LongDash },
            Outline = Casing(alpha: 150),
        });

        var top = coordinates[0];
        var label = new PointFeature(new MPoint(top.X, top.Y));
        label.Styles.Add(new LabelStyle
        {
            Text = $"Farthest reception {DisplayPreferences.Current.Format(Quantity.Distance, best.DistanceMeters)}",
            Font = new Font { Size = 11 },
            ForeColor = RangeColor,
            BackColor = new Brush(Color.FromArgb(200, 255, 255, 255)),
            Halo = new Pen(Color.White, 1),
        });

        // Where the record was set.
        var (bx, by) = SphericalMercator.FromLonLat(best.Longitude, best.Latitude);
        var spot = new PointFeature(new MPoint(bx, by));
        spot.Styles.Add(new SymbolStyle
        {
            SymbolType = SymbolType.Ellipse,
            SymbolScale = 0.35,
            Fill = new Brush(RangeColor),
            Outline = new Pen(Color.White, 1.5),
        });

        _rangeLayer.Features = [ring, label, spot];
    }

    /// <summary>Draws each chase car as a car symbol with its callsign beside it.</summary>
    private void DrawChaseVehicles()
    {
        if (_viewModel is null || _chaseLayer is null)
        {
            return;
        }

        _chaseLayer.Features = [
            .. _viewModel.ChaseVehicles.Select(vehicle =>
            {
                var (x, y) = SphericalMercator.FromLonLat(vehicle.Longitude, vehicle.Latitude);
                var feature = new PointFeature(new MPoint(x, y));
                feature.Styles.Add(CarStyle);
                feature.Styles.Add(new LabelStyle
                {
                    Text = vehicle.Callsign,
                    Offset = new Offset(0, -20),
                    Font = new Font { Size = 11 },
                    ForeColor = Color.FromArgb(255, 120, 20, 105),
                    BackColor = new Brush(Color.FromArgb(200, 255, 255, 255)),
                    Halo = new Pen(Color.White, 1),
                });
                return (IFeature)feature;
            })];
    }

    private void DrawPrediction()
    {
        if (_predictionLayer is null || _landingLayer is null)
        {
            return;
        }

        var prediction = _viewModel?.Prediction;
        if (prediction is null || !_viewModel!.ShowPrediction || prediction.Path.Count < 2)
        {
            _predictionLayer.Features = [];
            _landingLayer.Features = [];
            return;
        }

        var coordinates = new Coordinate[prediction.Path.Count];
        for (var i = 0; i < prediction.Path.Count; i++)
        {
            var (x, y) = SphericalMercator.FromLonLat(
                prediction.Path[i].Longitude, prediction.Path[i].Latitude);
            coordinates[i] = new Coordinate(x, y);
        }

        _predictionLayer.Features = [new GeometryFeature { Geometry = new LineString(coordinates) }];

        var (lx, ly) = SphericalMercator.FromLonLat(prediction.Longitude, prediction.Latitude);
        _landingLayer.Features = [new PointFeature(new MPoint(lx, ly))];
    }

    private void Detach()
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.MapDataChanged -= OnMapDataChanged;
        _viewModel.ZoomRequested -= OnZoomRequested;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = null;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Detach();
}

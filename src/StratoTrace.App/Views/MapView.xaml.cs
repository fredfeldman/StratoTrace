using System.Windows;
using System.Windows.Controls;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Projections;
using Mapsui.Styles;
using Mapsui.Tiling;
using NetTopologySuite.Geometries;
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

    private MapViewModel? _viewModel;
    private SignalXY? _altitudeSignal;
    private MemoryLayer? _trackLayer;
    private MemoryLayer? _positionLayer;
    private MemoryLayer? _receiverLayer;
    private MemoryLayer? _launchSiteLayer;
    private MemoryLayer? _predictionLayer;
    private MemoryLayer? _landingLayer;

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
        AltitudePlot.Plot.YLabel("Altitude (m)");
        AltitudePlot.Plot.HideGrid();
        AltitudePlot.Refresh();

        if (Map.Map.Layers.Count > 0)
        {
            return;
        }

        Map.Map.Layers.Add(OpenStreetMap.CreateTileLayer("StratoTrace"));

        _trackLayer = new MemoryLayer(TrackLayerName)
        {
            Style = new VectorStyle
            {
                Line = new Pen(Color.FromArgb(220, 220, 60, 30), 3),
            },
        };

        _positionLayer = new MemoryLayer(PositionLayerName)
        {
            Style = new SymbolStyle
            {
                SymbolScale = 0.8,
                Fill = new Brush(Color.FromArgb(255, 30, 120, 220)),
                Outline = new Pen(Color.White, 2),
            },
        };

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
                Outline = new Pen(Color.White, 1),
            },
        };

        _predictionLayer = new MemoryLayer(PredictionLayerName)
        {
            Style = new VectorStyle
            {
                Line = new Pen(Color.FromArgb(180, 240, 160, 20), 2) { PenStyle = PenStyle.Dash },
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

        Map.Map.Layers.Add(_trackLayer);
        Map.Map.Layers.Add(_predictionLayer);
        Map.Map.Layers.Add(_landingLayer);
        Map.Map.Layers.Add(_receiverLayer);
        Map.Map.Layers.Add(_launchSiteLayer);
        Map.Map.Layers.Add(_positionLayer);

        // Centre on Europe until a flight arrives.
        var (x, y) = SphericalMercator.FromLonLat(5, 50);
        Map.Map.Navigator.CenterOnAndZoomTo(new MPoint(x, y), 5000);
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
        var points = _viewModel?.SelectedTrack?.Snapshot();
        if (points is null or { Count: 0 })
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
            || _receiverLayer is null || _launchSiteLayer is null)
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

        var track = _viewModel.SelectedTrack;
        var points = track?.Snapshot();

        if (points is null or { Count: 0 })
        {
            _trackLayer.Features = [];
            _positionLayer.Features = [];
            AltitudePlot.Plot.Clear();
            AltitudePlot.Plot.Axes.DateTimeTicksBottom();
            AltitudePlot.Plot.YLabel("Altitude (m)");
            AltitudePlot.Plot.HideGrid();
            AltitudePlot.Refresh();
            Map.Refresh();
            return;
        }

        var times = points.Select(point => point.Timestamp.UtcDateTime.ToOADate()).ToArray();
        var altitudes = points.Select(point => point.AltitudeMeters).ToArray();
        AltitudePlot.Plot.Clear();
        _altitudeSignal = AltitudePlot.Plot.Add.SignalXY(times, altitudes);
        _altitudeSignal.LineWidth = 2;
        AltitudePlot.Plot.Axes.DateTimeTicksBottom();
        AltitudePlot.Plot.YLabel("Altitude (m)");
        AltitudePlot.Plot.HideGrid();
        AltitudePlot.Refresh();

        if (_viewModel.ShowTrack && points.Count >= 2)
        {
            var coordinates = new Coordinate[points.Count];
            for (var i = 0; i < points.Count; i++)
            {
                var (x, y) = SphericalMercator.FromLonLat(points[i].Longitude, points[i].Latitude);
                coordinates[i] = new Coordinate(x, y);
            }

            _trackLayer.Features = [new GeometryFeature { Geometry = new LineString(coordinates) }];
        }
        else
        {
            _trackLayer.Features = [];
        }

        var last = points[^1];
        var (px, py) = SphericalMercator.FromLonLat(last.Longitude, last.Latitude);
        _positionLayer.Features = [new PointFeature(new MPoint(px, py))];

        DrawPrediction();

        if (_viewModel.FollowTarget)
        {
            Map.Map.Navigator.CenterOn(new MPoint(px, py));
        }

        Map.Refresh();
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
        _viewModel = null;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Detach();
}

using System.Windows;
using System.Windows.Controls;
using StratoTrace.App.ViewModels;
using ScottPlot;
using ScottPlot.Plottables;

namespace StratoTrace.App.Views;

public partial class RadioView : UserControl
{
    private RadioViewModel? _viewModel;
    private Signal? _spectrumSignal;
    private Heatmap? _waterfallHeatmap;

    public RadioView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // A TabControl unloads the view when its tab is left and loads it again on return, while
        // DataContext stays the same and DataContextChanged does not fire: resubscribe here.
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.SpectrumUpdated -= OnSpectrumUpdated;
        _viewModel.SpectrumUpdated += OnSpectrumUpdated;
        OnSpectrumUpdated(this, EventArgs.Empty);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.SpectrumUpdated -= OnSpectrumUpdated;
        }

        _viewModel = e.NewValue as RadioViewModel;
        if (_viewModel is null)
        {
            return;
        }

        BuildPlots(_viewModel);
        _viewModel.SpectrumUpdated += OnSpectrumUpdated;

        if (_viewModel.Devices.Count == 0)
        {
            _viewModel.RefreshDevicesCommand.Execute(null);
        }
    }

    /// <summary>
    /// Both plots share these left and right margins, so the same bin lands at the same pixel
    /// column in each. Left of the spectrum is its dB axis; the waterfall leaves the same gap.
    /// </summary>
    private const float PlotLeftPadding = 55;
    private const float PlotRightPadding = 10;

    private void BuildPlots(RadioViewModel viewModel)
    {
        var bins = viewModel.SpectrumDb.Length;
        var rows = viewModel.Waterfall.GetLength(0);

        // Bin i is drawn at x = i on the spectrum and as the cell spanning i - 0.5 .. i + 0.5 on
        // the waterfall, so both put a signal in bin i at the same x.
        var left = -0.5;
        var right = bins - 0.5;

        SpectrumPlot.Plot.Clear();
        _spectrumSignal = SpectrumPlot.Plot.Add.Signal(viewModel.SpectrumDb);
        // Without explicit limits ScottPlot keeps its default -10..10 axes, showing only a sliver
        // of the 2048-bin spectrum.
        SpectrumPlot.Plot.Axes.SetLimits(left, right, -120, 0);
        SpectrumPlot.Plot.YLabel("dBFS");
        SpectrumPlot.Plot.HideGrid();
        SpectrumPlot.Plot.Layout.Fixed(new PixelPadding(left: PlotLeftPadding, right: PlotRightPadding, bottom: 30, top: 8));
        SpectrumPlot.Refresh();

        WaterfallPlot.Plot.Clear();
        _waterfallHeatmap = WaterfallPlot.Plot.Add.Heatmap(viewModel.Waterfall);
        _waterfallHeatmap.Colormap = new ScottPlot.Colormaps.Turbo();
        _waterfallHeatmap.ManualRange = new ScottPlot.Range(-110, -20);
        _waterfallHeatmap.Rectangle = new CoordinateRect(left: left, right: right, bottom: 0, top: rows);
        WaterfallPlot.Plot.Axes.Frameless();
        WaterfallPlot.Plot.Axes.SetLimits(left, right, 0, rows);
        WaterfallPlot.Plot.HideGrid();
        WaterfallPlot.Plot.Layout.Fixed(new PixelPadding(left: PlotLeftPadding, right: PlotRightPadding, bottom: 0, top: 0));
        WaterfallPlot.Refresh();
    }

    private void OnSpectrumUpdated(object? sender, EventArgs e)
    {
        // Signal and Heatmap hold the view model's arrays by reference, so only a redraw is needed.
        _waterfallHeatmap?.Update();

        SpectrumPlot.Refresh();
        WaterfallPlot.Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.SpectrumUpdated -= OnSpectrumUpdated;
        }
    }
}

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

    private void BuildPlots(RadioViewModel viewModel)
    {
        SpectrumPlot.Plot.Clear();
        _spectrumSignal = SpectrumPlot.Plot.Add.Signal(viewModel.SpectrumDb);
        // Without explicit limits ScottPlot keeps its default -10..10 axes, showing only a sliver
        // of the 2048-bin spectrum.
        SpectrumPlot.Plot.Axes.SetLimits(0, viewModel.SpectrumDb.Length - 1, -120, 0);
        SpectrumPlot.Plot.YLabel("dBFS");
        SpectrumPlot.Plot.HideGrid();
        SpectrumPlot.Refresh();

        WaterfallPlot.Plot.Clear();
        _waterfallHeatmap = WaterfallPlot.Plot.Add.Heatmap(viewModel.Waterfall);
        _waterfallHeatmap.Colormap = new ScottPlot.Colormaps.Turbo();
        _waterfallHeatmap.ManualRange = new ScottPlot.Range(-110, -20);
        WaterfallPlot.Plot.Axes.Frameless();
        WaterfallPlot.Plot.Axes.SetLimits(
            0, viewModel.Waterfall.GetLength(1), 0, viewModel.Waterfall.GetLength(0));
        WaterfallPlot.Plot.HideGrid();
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

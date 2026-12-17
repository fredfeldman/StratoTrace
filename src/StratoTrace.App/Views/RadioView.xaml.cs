using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using StratoTrace.App.ViewModels;
using ScottPlot;
using ScottPlot.Plottables;

namespace StratoTrace.App.Views;

public partial class RadioView : UserControl
{
    private RadioViewModel? _viewModel;
    private Signal? _spectrumSignal;
    private Heatmap? _waterfallHeatmap;
    private VerticalLine? _spectrumCursor;
    private VerticalLine? _waterfallCursor;
    private VerticalLine? _spectrumTuning;
    private VerticalLine? _waterfallTuning;
    private readonly List<Text> _markerLabels = [];
    private IReadOnlyList<SignalMarker>? _labelledMarkers;

    public RadioView()
    {
        InitializeComponent();

        // Tick spacing depends on the plot width.
        SpectrumPlot.SizeChanged += (_, _) => _labelledCenterHz = double.NaN;

        SpectrumPlot.MouseMove += (_, e) => ShowCursor(SpectrumPlot, e, withLevel: true);
        WaterfallPlot.MouseMove += (_, e) => ShowCursor(WaterfallPlot, e, withLevel: false);
        SpectrumPlot.MouseLeave += (_, _) => HideCursor();
        WaterfallPlot.MouseLeave += (_, _) => HideCursor();

        // The plots are a fixed view of the radio's window: a click tunes, a right-click centres
        // and the wheel steps, instead of ScottPlot's own pan and zoom.
        SpectrumPlot.UserInputProcessor.Disable();
        WaterfallPlot.UserInputProcessor.Disable();
        SpectrumPlot.PreviewMouseLeftButtonDown += (_, e) => TuneAtMouse(SpectrumPlot, e);
        WaterfallPlot.PreviewMouseLeftButtonDown += (_, e) => TuneAtMouse(WaterfallPlot, e);
        SpectrumPlot.PreviewMouseRightButtonDown += (_, e) => CentreAtMouse(SpectrumPlot, e);
        WaterfallPlot.PreviewMouseRightButtonDown += (_, e) => CentreAtMouse(WaterfallPlot, e);
        SpectrumPlot.PreviewMouseWheel += OnPlotMouseWheel;
        WaterfallPlot.PreviewMouseWheel += OnPlotMouseWheel;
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
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        OnSpectrumUpdated(this, EventArgs.Empty);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.SpectrumUpdated -= OnSpectrumUpdated;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = e.NewValue as RadioViewModel;
        if (_viewModel is null)
        {
            return;
        }

        BuildPlots(_viewModel);
        _viewModel.SpectrumUpdated += OnSpectrumUpdated;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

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
        SpectrumPlot.Plot.Layout.Fixed(new PixelPadding(left: PlotLeftPadding, right: PlotRightPadding, bottom: 44, top: 8));
        _labelledCenterHz = double.NaN;
        _spectrumCursor = AddCursorLine(SpectrumPlot.Plot);
        _spectrumTuning = AddTuningLine(SpectrumPlot.Plot);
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
        _waterfallCursor = AddCursorLine(WaterfallPlot.Plot);
        _waterfallTuning = AddTuningLine(WaterfallPlot.Plot);
        WaterfallPlot.Refresh();
    }

    private static VerticalLine AddTuningLine(Plot plot)
    {
        var line = plot.Add.VerticalLine(0);
        line.Color = Colors.Orange;
        line.LineWidth = 2;
        line.IsVisible = false;
        return line;
    }

    /// <summary>The spectrum bin <paramref name="hertz"/> falls in, or null with no spectrum yet.</summary>
    private double? BinOf(double hertz)
    {
        var rate = _viewModel?.SpectrumSampleRate ?? 0;
        if (rate <= 0)
        {
            return null;
        }

        var bins = _viewModel!.SpectrumDb.Length;
        return ((hertz - _viewModel.SpectrumCenterHz) * bins / rate) + (bins / 2.0);
    }

    /// <summary>The frequency under the mouse, or null off the plotted window.</summary>
    private double? FrequencyAt(ScottPlot.WPF.WpfPlot plot, MouseEventArgs e)
    {
        var rate = _viewModel?.SpectrumSampleRate ?? 0;
        if (rate <= 0)
        {
            return null;
        }

        var bins = _viewModel!.SpectrumDb.Length;
        var bin = plot.Plot.GetCoordinates(plot.GetPlotPixelPosition(e)).X;
        return bin < -0.5 || bin > bins - 0.5
            ? null
            : _viewModel.SpectrumCenterHz + ((bin - (bins / 2.0)) * rate / bins);
    }

    private void TuneAtMouse(ScottPlot.WPF.WpfPlot plot, MouseButtonEventArgs e)
    {
        if (_viewModel is not null && FrequencyAt(plot, e) is { } hertz)
        {
            _viewModel.TuneTo(hertz);
            e.Handled = true;
        }
    }

    private void OnPlotMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_viewModel is null || _viewModel.SpectrumSampleRate <= 0)
        {
            return;
        }

        if (Notches(e) is not 0 and var notches)
        {
            _viewModel.StepTuning(notches * StepMultiplier());
        }

        e.Handled = true;
    }

    /// <summary>A right-click on the spectrum or waterfall moves the radio's centre there.</summary>
    private void CentreAtMouse(ScottPlot.WPF.WpfPlot plot, MouseButtonEventArgs e)
    {
        if (_viewModel is not null && FrequencyAt(plot, e) is { } hertz)
        {
            _viewModel.CentreAt(hertz);
            e.Handled = true;
        }
    }

    /// <summary>Shift steps ten at a time and Ctrl a hundred, for the arrows, keys and wheel.</summary>
    private static int StepMultiplier() =>
        Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? 100
        : Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10
        : 1;

    /// <summary>
    /// Applies whatever was typed in <paramref name="box"/> but not entered yet, so a step starts
    /// from what the box shows.
    /// </summary>
    private static void CommitTyped(TextBox box) =>
        BindingOperations.GetBindingExpression(box, TextBox.TextProperty)?.UpdateSource();

    private void StepCentre(int direction)
    {
        CommitTyped(RadioFrequencyBox);
        _viewModel?.StepCentre(direction * StepMultiplier());
    }

    private void StepTune(int direction)
    {
        CommitTyped(TuningFrequencyBox);
        _viewModel?.StepTuning(direction * StepMultiplier());
    }

    private void OnCentreUp(object sender, RoutedEventArgs e) => StepCentre(1);

    private void OnCentreDown(object sender, RoutedEventArgs e) => StepCentre(-1);

    private void OnTuneUp(object sender, RoutedEventArgs e) => StepTune(1);

    private void OnTuneDown(object sender, RoutedEventArgs e) => StepTune(-1);

    private void OnCentreBoxWheel(object sender, MouseWheelEventArgs e)
    {
        if (Notches(e) is not 0 and var notches)
        {
            StepCentre(notches);
        }

        e.Handled = true;
    }

    private void OnTuneBoxWheel(object sender, MouseWheelEventArgs e)
    {
        if (Notches(e) is not 0 and var notches)
        {
            StepTune(notches);
        }

        e.Handled = true;
    }

    private void OnCentreBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (ArrowDirection(e) is { } direction)
        {
            StepCentre(direction);
            e.Handled = true;
        }
    }

    private void OnTuneBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (ArrowDirection(e) is { } direction)
        {
            StepTune(direction);
            e.Handled = true;
        }
    }

    private int _wheelDelta;

    /// <summary>
    /// Whole wheel notches turned, signed: a fast turn can deliver several in one event (120
    /// each), and a smooth-scrolling wheel fractions of one, which add up until a notch is reached.
    /// </summary>
    private int Notches(MouseWheelEventArgs e)
    {
        if (Math.Sign(e.Delta) != Math.Sign(_wheelDelta))
        {
            _wheelDelta = 0;
        }

        _wheelDelta += e.Delta;
        var notches = _wheelDelta / Mouse.MouseWheelDeltaForOneLine;
        _wheelDelta -= notches * Mouse.MouseWheelDeltaForOneLine;
        return notches;
    }

    /// <summary>+1 for Up, -1 for Down, else null.</summary>
    private static int? ArrowDirection(KeyEventArgs e) => e.Key switch
    {
        Key.Up => 1,
        Key.Down => -1,
        _ => null,
    };

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RadioViewModel.TuningFrequencyMhz))
        {
            UpdateTuningLine();
            SpectrumPlot.Refresh();
            WaterfallPlot.Refresh();
        }
    }

    /// <summary>Marks the tuning frequency on both plots, while it is in the window.</summary>
    private void UpdateTuningLine()
    {
        if (_viewModel is null || _spectrumTuning is null || _waterfallTuning is null)
        {
            return;
        }

        var bins = _viewModel.SpectrumDb.Length;
        var bin = BinOf(_viewModel.TuningFrequencyMhz * 1e6);
        var visible = bin is { } b && b >= -0.5 && b <= bins - 0.5;
        _spectrumTuning.IsVisible = visible;
        _waterfallTuning.IsVisible = visible;
        if (visible)
        {
            _spectrumTuning.X = bin!.Value;
            _waterfallTuning.X = bin.Value;
        }
    }

    private static VerticalLine AddCursorLine(Plot plot)
    {
        var line = plot.Add.VerticalLine(0);
        line.Color = Colors.White.WithAlpha(0.7);
        line.LineWidth = 1;
        line.LinePattern = LinePattern.Dashed;
        line.IsVisible = false;
        return line;
    }

    /// <summary>
    /// Shows the frequency under the mouse, with a matching line on both plots. Both plots share
    /// the same bin axis, so the line lands on the same signal in the spectrum and the waterfall.
    /// </summary>
    private void ShowCursor(ScottPlot.WPF.WpfPlot plot, MouseEventArgs e, bool withLevel)
    {
        if (_viewModel is null || _spectrumCursor is null || _waterfallCursor is null)
        {
            return;
        }

        var rate = _viewModel.SpectrumSampleRate;
        var bins = _viewModel.SpectrumDb.Length;
        var bin = plot.Plot.GetCoordinates(plot.GetPlotPixelPosition(e)).X;
        if (rate <= 0 || bin < -0.5 || bin > bins - 0.5)
        {
            HideCursor();
            return;
        }

        var hz = _viewModel.SpectrumCenterHz + ((bin - (bins / 2.0)) * rate / bins);
        var text = $"{(hz / 1e6).ToString("F4", CultureInfo.CurrentCulture)} MHz";
        if (withLevel)
        {
            var level = _viewModel.SpectrumDb[Math.Clamp((int)Math.Round(bin), 0, bins - 1)];
            text += $"  {level.ToString("F0", CultureInfo.CurrentCulture)} dBFS";
        }

        CursorReadoutText.Text = text;

        // Beside the mouse, flipped to the left near the right-hand edge so it stays on screen.
        var at = e.GetPosition(PlotArea);
        CursorReadout.Visibility = Visibility.Visible;
        CursorReadout.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = CursorReadout.DesiredSize.Width;
        Canvas.SetLeft(CursorReadout, at.X + 14 + width > PlotArea.ActualWidth ? at.X - 14 - width : at.X + 14);
        Canvas.SetTop(CursorReadout, Math.Max(0, at.Y - 26));

        _spectrumCursor.X = bin;
        _waterfallCursor.X = bin;
        _spectrumCursor.IsVisible = true;
        _waterfallCursor.IsVisible = true;
        SpectrumPlot.Refresh();
        WaterfallPlot.Refresh();
    }

    private void HideCursor()
    {
        CursorReadout.Visibility = Visibility.Collapsed;
        if (_spectrumCursor is null || _waterfallCursor is null || !_spectrumCursor.IsVisible)
        {
            return;
        }

        _spectrumCursor.IsVisible = false;
        _waterfallCursor.IsVisible = false;
        SpectrumPlot.Refresh();
        WaterfallPlot.Refresh();
    }

    private double _labelledCenterHz = double.NaN;
    private double _labelledSampleRate = double.NaN;

    /// <summary>
    /// The plot is drawn in bins, which keeps the spectrum and waterfall aligned; the ticks are
    /// placed at round frequencies and labelled in MHz. Rebuilt whenever the radio is retuned.
    /// </summary>
    private void UpdateFrequencyAxis()
    {
        if (_viewModel is null)
        {
            return;
        }

        var center = _viewModel.SpectrumCenterHz;
        var rate = _viewModel.SpectrumSampleRate;
        if (rate <= 0 || (center == _labelledCenterHz && rate == _labelledSampleRate
                && ReferenceEquals(_labelledMarkers, _viewModel.SignalMarkers)))
        {
            return;
        }

        DrawSignalMarkers(center, rate);

        _labelledCenterHz = center;
        _labelledSampleRate = rate;

        var bins = _viewModel.SpectrumDb.Length;
        var lowHz = center - (rate / 2);
        var highHz = center + (rate / 2);

        // The smallest round step that keeps the labels from crowding each other.
        double[] stepsHz = [10e3, 20e3, 25e3, 50e3, 100e3, 200e3, 250e3, 500e3, 1e6, 2e6, 2.5e6, 5e6];
        var maxTicks = Math.Max(4, (int)(SpectrumPlot.ActualWidth / 90));
        var step = stepsHz.FirstOrDefault(candidate => rate / candidate <= maxTicks, stepsHz[^1]);

        var ticks = new ScottPlot.TickGenerators.NumericManual();
        for (var hz = Math.Ceiling(lowHz / step) * step; hz <= highHz; hz += step)
        {
            var bin = ((hz - center) * bins / rate) + (bins / 2.0);
            ticks.AddMajor(bin, (hz / 1e6).ToString("0.0##", System.Globalization.CultureInfo.CurrentCulture));
        }

        SpectrumPlot.Plot.Axes.Bottom.TickGenerator = ticks;
        SpectrumPlot.Plot.XLabel("MHz");
    }

    /// <summary>Names each known signal (the simulated sondes) above its peak on the spectrum.</summary>
    private void DrawSignalMarkers(double center, double rate)
    {
        foreach (var label in _markerLabels)
        {
            SpectrumPlot.Plot.Remove(label);
        }

        _markerLabels.Clear();
        _labelledMarkers = _viewModel!.SignalMarkers;

        var bins = _viewModel.SpectrumDb.Length;
        foreach (var marker in _labelledMarkers)
        {
            var bin = ((marker.FrequencyHz - center) * bins / rate) + (bins / 2.0);
            if (bin < 0 || bin > bins - 1)
            {
                continue;
            }

            var label = SpectrumPlot.Plot.Add.Text(marker.Label, bin, -8);
            label.LabelFontSize = 11;
            label.LabelBold = true;
            label.LabelFontColor = Colors.Black;
            label.LabelBackgroundColor = Colors.White.WithAlpha(0.8);
            label.LabelAlignment = Alignment.UpperCenter;
            _markerLabels.Add(label);
        }
    }

    private void OnSpectrumUpdated(object? sender, EventArgs e)
    {
        UpdateFrequencyAxis();
        UpdateTuningLine();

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
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }
    }
}

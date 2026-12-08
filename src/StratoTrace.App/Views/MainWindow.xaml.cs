using System.ComponentModel;
using System.Windows;
using StratoTrace.App.ViewModels;
using Serilog;

namespace StratoTrace.App.Views;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private bool _shutdownComplete;
    private bool _shuttingDown;

    public MainWindow(MainWindowViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Closing += OnClosing;
        SourceInitialized += (_, _) => RestorePlacement();
        LocationChanged += (_, _) => RememberPlacement();
        SizeChanged += (_, _) => RememberPlacement();
        StateChanged += (_, _) => RememberPlacement();
        Loaded += (_, _) => RememberPlacement();

        // The TabControl selects its first tab as the tabs are created, which overwrites the
        // saved tab through the binding before it can be shown: put it back once loaded.
        var savedTab = viewModel.LoadedSettings.SelectedTab ?? 0;
        Loaded += (_, _) => Tabs.SelectedIndex = Math.Clamp(savedTab, 0, Tabs.Items.Count - 1);
    }

    /// <summary>Puts the window back where it was, if that is still on a screen.</summary>
    private void RestorePlacement()
    {
        if (_viewModel.WindowBounds is { } bounds && bounds.Width >= 400 && bounds.Height >= 300)
        {
            // A monitor may have been unplugged since: keep the title bar reachable.
            var screen = new Rect(
                SystemParameters.VirtualScreenLeft,
                SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth,
                SystemParameters.VirtualScreenHeight);
            var titleBar = new Rect(bounds.Left, bounds.Top, bounds.Width, 30);
            if (screen.IntersectsWith(titleBar))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = bounds.Left;
                Top = bounds.Top;
                Width = Math.Min(bounds.Width, screen.Width);
                Height = Math.Min(bounds.Height, screen.Height);
            }
        }

        if (_viewModel.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void RememberPlacement()
    {
        if (!IsLoaded || WindowState == WindowState.Minimized)
        {
            return;
        }

        // RestoreBounds is the normal size even while maximised, so un-maximising next time works.
        _viewModel.WindowBounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, ActualWidth, ActualHeight)
            : RestoreBounds;
        _viewModel.WindowMaximized = WindowState == WindowState.Maximized;
    }

    /// <summary>
    /// Stops decoders and the radio asynchronously before the window goes away. Doing this later,
    /// from Application.OnExit, would block the UI thread on disposal whose awaits need the UI
    /// thread to finish, hanging the process with the SDR still claimed.
    /// </summary>
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_shutdownComplete)
        {
            return;
        }

        e.Cancel = true;
        if (_shuttingDown)
        {
            return;
        }

        _shuttingDown = true;
        IsEnabled = false;
        Title += " - closing…";

        try
        {
            RememberPlacement();
            _viewModel.SaveSettings();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not save settings on close");
        }

        try
        {
            // Decoders first: they consume the radio's samples.
            await _viewModel.Decode.DisposeAsync();
            await _viewModel.Radio.DisposeAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error while stopping on close");
        }

        _shutdownComplete = true;

        // When nothing was running the awaits above complete synchronously, so we can still be
        // inside this Closing event; WPF throws if Close is called from there. Close afterwards.
        _ = Dispatcher.BeginInvoke(Close);
    }
}

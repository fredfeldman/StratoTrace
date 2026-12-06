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

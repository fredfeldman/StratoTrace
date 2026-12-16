using System.Globalization;
using System.Net.Http;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StratoTrace.App.Services;
using StratoTrace.App.ViewModels;
using StratoTrace.App.Views;
using StratoTrace.Data;
using StratoTrace.Data.AeroHub;
using StratoTrace.Data.SondeHub;
using StratoTrace.Decoders;
using StratoTrace.Sdr;
using StratoTrace.Sdr.Sdrplay;
using Serilog;

namespace StratoTrace.App;

public partial class App : Application
{
    private IHost? _host;

    /// <summary>Where the log files are written.</summary>
    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StratoTrace",
        "logs");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Errors outside the UI thread: a decoder, radio or upload task. Without these they would
        // end the app with nothing in the log, or vanish without trace.
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // WPF reads and writes numbers in en-US unless told otherwise, so "59,33" typed by a user
        // whose Windows uses a decimal comma would be refused. Use the user's own format, as the
        // rest of the app's figures already do.
        FrameworkElement.LanguageProperty.OverrideMetadata(
            typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag)));

        // Before anything opens the data folders: they may still carry the old RadioSonde name.
        var migrationNotes = LegacyDataMigration.Run();

        ConfigureLogging();
        foreach (var note in migrationNotes)
        {
            Log.Information("Rename migration: {Note}", note);
        }

        var problems = new List<string>();
        if (migrationNotes.Any(note => note.StartsWith("Could not", StringComparison.Ordinal)))
        {
            problems.Add("Some data from the old RadioSonde name could not be moved; see the log");
        }

        _host = Host.CreateDefaultBuilder()
            .UseSerilog()
            .ConfigureServices(ConfigureServices)
            .Build();

        _host.Start();
        _host.Services.GetRequiredService<FlightSessionLogger>();

        if (InitializeDatabase() is { } databaseProblem)
        {
            problems.Add(databaseProblem);
            _host.Services.GetRequiredService<SondesViewModel>().DatabaseProblem =
                $"{databaseProblem}. Decoding, the map and SondeHub still work. Details are in the log ({LogDirectory}).";
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        SessionEnding += OnSessionEnding;

        // Problems at startup show in the status bar, not only in the log.
        if (problems.Count > 0)
        {
            _host.Services.GetRequiredService<MainWindowViewModel>().StartupProblem = string.Join("; ", problems);
        }

        _host.Services.GetRequiredService<MainWindow>().Show();
    }

    /// <summary>
    /// Windows is logging off or shutting down. The window's Closing event is not raised then, so
    /// save the settings here, or every change since the last save would be lost.
    /// </summary>
    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        try
        {
            _host?.Services.GetRequiredService<MainWindowViewModel>().SaveSettings();
            Log.Information("Settings saved as Windows {Reason}", e.ReasonSessionEnding);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not save settings as Windows was ending the session");
        }

        Log.CloseAndFlush();
    }

    /// <summary>Opens or upgrades the sonde catalogue; returns what went wrong, or null.</summary>
    private string? InitializeDatabase()
    {
        try
        {
            using var scope = _host!.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<DatabaseInitializer>()
                .InitializeAsync().GetAwaiter().GetResult();
            return null;
        }
        catch (Exception ex)
        {
            // A broken catalogue must not stop the radio from working.
            Log.Error(ex, "Database initialisation failed; the Sondes tab will be unavailable");
            return $"The sonde catalogue could not be opened ({ex.GetBaseException().Message})";
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            // MainWindow.Closing has already stopped the radio and decoders. Dispose the rest off
            // the UI thread: awaiting here on the dispatcher would deadlock any continuation that
            // needs it. Bounded, so a stuck service cannot keep the process alive.
            var host = _host;
            var shutdown = Task.Run(async () =>
            {
                await host.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                if (host is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    host.Dispose();
                }
            });

            try
            {
                if (!shutdown.Wait(TimeSpan.FromSeconds(10)))
                {
                    Log.Warning("Host shutdown timed out");
                }
            }
            catch (AggregateException ex)
            {
                Log.Error(ex, "Host shutdown failed");
            }
        }

        Log.CloseAndFlush();
        base.OnExit(e);
    }

    private static void ConfigureLogging()
    {
        var logDirectory = LogDirectory;

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Debug()
            .WriteTo.File(
                Path.Combine(logDirectory, "stratotrace-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14)
            .CreateLogger();
    }

    private static void ConfigureServices(HostBuilderContext context, IServiceCollection services)
    {
        // SDRplay radios are opened the way HackRFTools does it (SDRconnect or the SDRplay API), not through SoapySDR.
        services.AddSingleton<SdrplayOptions>();
        services.AddSingleton<IRadioDeviceFactory, SdrplayRadioDeviceFactory>();
        services.AddSingleton<IRadioDeviceFactory, StratoTrace.Sdr.BladeRf.BladeRfRadioDeviceFactory>();
        services.AddSingleton<IRadioDeviceFactory, SoapyRadioDeviceFactory>();
        services.AddSingleton<RadioDeviceRegistry>();
        services.AddSingleton<IqDistributor>();
        services.AddSingleton<IqRecorder>();
        services.AddSingleton<RadioSession>();
        services.AddSingleton<SondeAudioService>();
        services.AddSingleton<DecoderCatalog>();
        services.AddSingleton<SondeTrackService>();
        services.AddSingleton<FlightSessionLogger>();
        services.AddSingleton<SondeTuningService>();
        services.AddSingleton<BandScanService>();
        services.AddSingleton<MultiDecodeService>();
        services.AddSingleton<SondeWatchService>();
        services.AddSingleton<AppSettingsStore>();
        services.AddSingleton(provider => new SondeHubUploader(
            new HttpClient { Timeout = TimeSpan.FromSeconds(20) },
            provider.GetRequiredService<ILogger<SondeHubUploader>>(),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "StratoTrace",
                "sondehub"),
            sendToSondeHub: SettingsViewModel.SondeHubUploadsAvailable));

        services.AddSingleton(provider => new ChaseVehicleFeed(
            new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
            {
                Timeout = TimeSpan.FromSeconds(20),
            },
            provider.GetRequiredService<ILogger<ChaseVehicleFeed>>(),
            $"{SettingsViewModel.SoftwareName}/{SettingsViewModel.SoftwareVersion}"));

        services.AddSingleton(provider => new AeroHubSondeFeed(
            provider.GetRequiredService<ILogger<AeroHubSondeFeed>>(),
            SettingsViewModel.SoftwareVersion));

        Directory.CreateDirectory(Path.GetDirectoryName(StratoTraceDbContext.DefaultDatabasePath)!);
        services.AddDbContext<StratoTraceDbContext>(options =>
            options.UseSqlite($"Data Source={StratoTraceDbContext.DefaultDatabasePath}"));
        services.AddScoped<SondeCatalog>();
        services.AddScoped<DatabaseInitializer>();
        services.AddScoped<SondeHubImporter>(provider => new SondeHubImporter(
            provider.GetRequiredService<StratoTraceDbContext>(),
            new HttpClient(),
            provider.GetRequiredService<ILogger<SondeHubImporter>>()));

        services.AddSingleton<ListenViewModel>();
        services.AddSingleton<RadioViewModel>();
        services.AddSingleton<DecodeViewModel>();
        services.AddSingleton<MapViewModel>();
        services.AddSingleton<SondesViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<MainWindow>();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Fatal(e.Exception, "Unhandled UI exception");
        e.Handled = true;
        ReportError(e.Exception, stillRunning: true);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        // The process ends after this; get the error into the log first.
        Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception on a background thread");
        Log.CloseAndFlush();
        if (e.ExceptionObject is Exception ex)
        {
            try
            {
                Dispatcher.Invoke(() => ReportError(ex, stillRunning: false));
            }
            catch
            {
                // Nothing more can be done; the log has it.
            }
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        // A background task failed and nothing waited for it. Log it, and keep running.
        Log.Error(e.Exception, "Unobserved background task error");
        e.SetObserved();
    }

    /// <summary>Tells the user what went wrong and where the details are, offering the log folder.</summary>
    private static void ReportError(Exception ex, bool stillRunning)
    {
        var answer = MessageBox.Show(
            $"Something went wrong: {ex.GetBaseException().Message}\n\n" +
            (stillRunning
                ? "StratoTrace is still running, but what you were doing may not have finished. "
                : "StratoTrace has to close. ") +
            $"The details are in the log in:\n{LogDirectory}\n\n" +
            "Open the log folder? Sending the latest log with a bug report helps get it fixed.",
            "StratoTrace",
            MessageBoxButton.YesNo,
            MessageBoxImage.Error,
            MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(LogDirectory) { UseShellExecute = true });
            }
            catch (Exception openError)
            {
                Log.Warning(openError, "Could not open the log folder");
            }
        }
    }
}


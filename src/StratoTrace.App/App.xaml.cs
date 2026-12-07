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
using StratoTrace.Data.SondeHub;
using StratoTrace.Decoders;
using StratoTrace.Sdr;
using Serilog;

namespace StratoTrace.App;

public partial class App : Application
{
    private IHost? _host;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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

        _host = Host.CreateDefaultBuilder()
            .UseSerilog()
            .ConfigureServices(ConfigureServices)
            .Build();

        _host.Start();
        _host.Services.GetRequiredService<FlightSessionLogger>();

        InitializeDatabase();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        SessionEnding += OnSessionEnding;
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

    private void InitializeDatabase()
    {
        try
        {
            using var scope = _host!.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<DatabaseInitializer>()
                .InitializeAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            // A broken catalogue must not stop the radio from working.
            Log.Error(ex, "Database initialisation failed; the Sondes tab will be unavailable");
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
        var logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StratoTrace",
            "logs");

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
        services.AddSingleton<IRadioDeviceFactory, SoapyRadioDeviceFactory>();
        services.AddSingleton<RadioDeviceRegistry>();
        services.AddSingleton<IqDistributor>();
        services.AddSingleton<IqRecorder>();
        services.AddSingleton<RadioSession>();
        services.AddSingleton<DecoderCatalog>();
        services.AddSingleton<SondeTrackService>();
        services.AddSingleton<FlightSessionLogger>();
        services.AddSingleton<SondeTuningService>();
        services.AddSingleton<BandScanService>();
        services.AddSingleton<MultiDecodeService>();
        services.AddSingleton<AppSettingsStore>();
        services.AddSingleton(provider => new SondeHubUploader(
            new HttpClient { Timeout = TimeSpan.FromSeconds(20) },
            provider.GetRequiredService<ILogger<SondeHubUploader>>(),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "StratoTrace",
                "sondehub")));

        Directory.CreateDirectory(Path.GetDirectoryName(StratoTraceDbContext.DefaultDatabasePath)!);
        services.AddDbContext<StratoTraceDbContext>(options =>
            options.UseSqlite($"Data Source={StratoTraceDbContext.DefaultDatabasePath}"));
        services.AddScoped<SondeCatalog>();
        services.AddScoped<DatabaseInitializer>();
        services.AddScoped<SondeHubImporter>(provider => new SondeHubImporter(
            provider.GetRequiredService<StratoTraceDbContext>(),
            new HttpClient(),
            provider.GetRequiredService<ILogger<SondeHubImporter>>()));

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
        MessageBox.Show(e.Exception.Message, "StratoTrace", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}


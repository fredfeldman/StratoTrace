using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using StratoTrace.Core;
using StratoTrace.Sdr;
using StratoTrace.Sdr.Simulation;

namespace StratoTrace.App.Services;

/// <summary>
/// Owns the open radio and fans its IQ out to every consumer that needs it — the spectrum
/// display, the recorder, and one pipeline per sonde being decoded. Shared by all tabs so the
/// device is opened exactly once.
/// </summary>
public sealed class RadioSession : IAsyncDisposable
{
    private readonly RadioDeviceRegistry _registry;
    private readonly IqDistributor _distributor;
    private readonly ILogger<RadioSession> _logger;

    private CancellationTokenSource? _cts;
    // A replayed capture or the simulator: a source that is not a live radio.
    private IRadioDevice? _replayDevice;
    private int _disposed;

    public RadioSession(
        RadioDeviceRegistry registry,
        IqDistributor distributor,
        ILogger<RadioSession> logger)
    {
        _registry = registry;
        _distributor = distributor;
        _logger = logger;
    }

    public event EventHandler? StateChanged;

    public IRadioDevice? Device { get; private set; }

    public bool IsStreaming => Device is not null && _distributor.IsRunning;

    /// <summary>
    /// True while a recording is replayed or the simulator runs, rather than a radio receiving:
    /// what is decoded then is shown but never saved or uploaded.
    /// </summary>
    public bool IsReplaying => _replayDevice is not null && ReferenceEquals(Device, _replayDevice);

    public double CenterFrequency => Device?.CenterFrequency ?? 0;

    public double SampleRate => Device?.SampleRate ?? 0;

    public IReadOnlyList<RadioDeviceInfo> Enumerate() => _registry.Enumerate();

    /// <summary>Why no radio can be looked for at all (SoapySDR missing); null when one can.</summary>
    public string? BackendProblem => _registry.UnavailableReason;

    /// <summary>Adds a consumer of the live IQ stream. Blocks handed out must be disposed.</summary>
    public ChannelReader<IqBlock> Subscribe(int capacity = 8) => _distributor.Subscribe(capacity);

    public void Unsubscribe(ChannelReader<IqBlock> reader) => _distributor.Unsubscribe(reader);

    /// <summary>How many blocks a consumer was offered, and how many it lost by falling behind.</summary>
    public IqSubscriberStatistics Statistics(ChannelReader<IqBlock> reader) => _distributor.Statistics(reader);

    public async Task<IRadioDevice> StartAsync(RadioDeviceInfo info, Action<IRadioDevice> configure)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(configure);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        await StopAsync().ConfigureAwait(false);

        var device = await _registry.OpenAsync(info).ConfigureAwait(false);

        try
        {
            configure(device);

            _cts = new CancellationTokenSource();
            await device.StartAsync(_cts.Token).ConfigureAwait(false);

            // Subscribers attached before Start still receive everything from the first block.
            _distributor.Start(device.Samples, _cts.Token);
        }
        catch
        {
            // Device was never published, so StopAsync would not close it: release the SDR here.
            await AbortStartAsync().ConfigureAwait(false);
            await _registry.CloseAsync().ConfigureAwait(false);
            throw;
        }

        Device = device;
        _logger.LogInformation(
            "Session started on {Device} at {Frequency:N0} Hz / {Rate:N0} S/s",
            info.Label, device.CenterFrequency, device.SampleRate);

        StateChanged?.Invoke(this, EventArgs.Empty);
        return device;
    }

    /// <summary>
    /// Runs the session from a recorded capture instead of hardware. Parameters come from the
    /// WAV header or the recorder's sidecar, so a capture can be replayed without extra input.
    /// </summary>
    public async Task<IRadioDevice> StartReplayAsync(string capturePath, bool loop = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capturePath);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        await StopAsync().ConfigureAwait(false);

        var options = IqReplayRadioDevice.OptionsForFile(capturePath, loop);
        var device = new IqReplayRadioDevice(options);

        try
        {
            _cts = new CancellationTokenSource();
            await device.StartAsync(_cts.Token).ConfigureAwait(false);
            _distributor.Start(device.Samples, _cts.Token);
        }
        catch
        {
            await AbortStartAsync().ConfigureAwait(false);
            await device.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _replayDevice = device;
        Device = device;

        _logger.LogInformation(
            "Replaying {Path} at {Frequency:N0} Hz / {Rate:N0} S/s",
            capturePath, device.CenterFrequency, device.SampleRate);

        StateChanged?.Invoke(this, EventArgs.Empty);
        return device;
    }

    /// <summary>Runs the session from simulated sondes, one of each type given, in noise.</summary>
    public async Task<SimulatedRadioDevice> StartSimulationAsync(
        IReadOnlyList<SondeSignalProfile> profiles, double centerHz, double sampleRate)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        await StopAsync().ConfigureAwait(false);

        var device = new SimulatedRadioDevice(profiles, centerHz, sampleRate, _logger);
        try
        {
            _cts = new CancellationTokenSource();
            await device.StartAsync(_cts.Token).ConfigureAwait(false);
            _distributor.Start(device.Samples, _cts.Token);
        }
        catch
        {
            await AbortStartAsync().ConfigureAwait(false);
            await device.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _replayDevice = device;
        Device = device;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return device;
    }

    private async Task AbortStartAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            cts.Dispose();
        }

        await _distributor.StopAsync().ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            cts.Dispose();
        }

        await _distributor.StopAsync().ConfigureAwait(false);

        var replay = Interlocked.Exchange(ref _replayDevice, null);
        if (replay is not null)
        {
            Device = null;
            await replay.DisposeAsync().ConfigureAwait(false);
            StateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (Device is not null)
        {
            Device = null;
            await _registry.CloseAsync().ConfigureAwait(false);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        await _distributor.DisposeAsync().ConfigureAwait(false);
    }
}

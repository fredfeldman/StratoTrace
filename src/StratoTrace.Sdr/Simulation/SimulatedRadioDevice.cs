using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;

namespace StratoTrace.Sdr.Simulation;

/// <summary>
/// A radio that receives simulated sondes in receiver noise, so each type's signal can be seen on
/// the spectrum and waterfall without hardware. The sondes stay on fixed frequencies; retuning the
/// radio moves the window over them, as with a real receiver.
/// </summary>
public sealed class SimulatedRadioDevice : IRadioDevice
{
    public const int BlockSize = 16384;

    /// <summary>Per-component noise level: about -40 dBFS in the whole band.</summary>
    private const float NoiseSigma = 0.007f;

    /// <summary>Each sonde about 30 dB above the noise in a 12 kHz channel.</summary>
    private const float SignalAmplitude = 0.03f;

    private readonly ILogger _logger;
    private readonly Channel<IqBlock> _samples;
    private readonly Dictionary<string, string> _settings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Random _noise = new(1729);

    private CancellationTokenSource? _cts;
    private Task? _task;
    private long _sampleIndex;
    private int _disposed;

    /// <param name="profiles">The sonde types to transmit, one sonde each.</param>
    /// <param name="centerHz">Where the radio starts tuned; the sondes are placed around it.</param>
    public SimulatedRadioDevice(
        IReadOnlyList<SondeSignalProfile> profiles, double centerHz, double sampleRate, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        if (profiles.Count == 0)
        {
            throw new ArgumentException("Choose at least one sonde type to simulate.", nameof(profiles));
        }

        _logger = logger ?? NullLogger.Instance;
        CenterFrequency = centerHz;
        SampleRate = sampleRate;

        var frequencies = PlaceSondes(profiles.Count, centerHz, sampleRate);
        Transmitters = [.. profiles.Select((profile, i) =>
            new SimulatedTransmitter(profile, frequencies[i], SignalAmplitude, seed: 4000 + i))];

        Info = new RadioDeviceInfo
        {
            Driver = "simulator",
            Label = "Simulator",
            DeviceString = "driver=simulator",
        };

        Capabilities = new RadioDeviceCapabilities
        {
            HardwareKey = "Simulator",
            FrequencyRange = new ValueRange(380e6, 420e6),
            SampleRates = [sampleRate],
            Antennas = ["Simulator"],
            OverallGainRange = new ValueRange(0, 0),
            SupportsAutomaticGain = false,
            SupportsDcOffsetCorrection = true,
        };

        _samples = Channel.CreateBounded<IqBlock>(
            new BoundedChannelOptions(16)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = true,
            });
    }

    /// <summary>The simulated sondes and the frequencies they transmit on.</summary>
    public IReadOnlyList<SimulatedTransmitter> Transmitters { get; }

    public RadioDeviceInfo Info { get; }

    public RadioDeviceCapabilities Capabilities { get; }

    public bool IsStreaming => _task is { IsCompleted: false };

    public double CenterFrequency { get; private set; }

    public double SampleRate { get; }

    public ChannelReader<IqBlock> Samples => _samples.Reader;

    /// <summary>
    /// Spreads the sondes across the middle 80% of the window, on a 10 kHz raster like real
    /// sonde channels, keeping clear of the exact centre. A single sonde sits 100 kHz up.
    /// </summary>
    public static double[] PlaceSondes(int count, double centerHz, double sampleRate)
    {
        if (count == 1)
        {
            return [Math.Round((centerHz + Math.Min(100e3, sampleRate * 0.2)) / 10e3) * 10e3];
        }

        var span = sampleRate * 0.8;
        var frequencies = new double[count];
        for (var i = 0; i < count; i++)
        {
            var offset = (-span / 2) + (span * i / (count - 1));
            if (Math.Abs(offset) < sampleRate * 0.02)
            {
                offset += sampleRate * 0.04;
            }

            frequencies[i] = Math.Round((centerHz + offset) / 10e3) * 10e3;
        }

        return frequencies;
    }

    public void SetCenterFrequency(double hertz) => CenterFrequency = Capabilities.FrequencyRange.Clamp(hertz);

    // The sondes are placed for one sample rate; choose another by starting the simulator again.
    public void SetSampleRate(double samplesPerSecond)
    {
    }

    public void SetAntenna(string antenna)
    {
    }

    public void SetGain(double decibels)
    {
    }

    public void SetGain(string element, double decibels)
    {
    }

    public void SetAutomaticGain(bool enabled)
    {
    }

    public void SetFrequencyCorrection(double partsPerMillion)
    {
    }

    public void WriteDriverSetting(string key, string value) => _settings[key] = value;

    public string? ReadDriverSetting(string key) => _settings.GetValueOrDefault(key);

    /// <summary>Fills <paramref name="destination"/> with noise plus every sonde in the window.</summary>
    public void Render(Span<Complex32> destination)
    {
        for (var i = 0; i < destination.Length; i++)
        {
            // Box-Muller: two independent Gaussian values per pair of uniforms.
            var radius = NoiseSigma * MathF.Sqrt(-2f * MathF.Log(1f - _noise.NextSingle()));
            var (sin, cos) = MathF.SinCos(2f * MathF.PI * _noise.NextSingle());
            destination[i] = new Complex32(radius * cos, radius * sin);
        }

        var center = CenterFrequency;
        foreach (var transmitter in Transmitters)
        {
            transmitter.Render(destination, center, SampleRate);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (IsStreaming)
        {
            return Task.CompletedTask;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cts.Token;
        _task = Task.Run(() => RunAsync(token), CancellationToken.None);

        _logger.LogInformation(
            "Simulating {Sondes} at {SampleRate:N0} S/s",
            string.Join(", ", Transmitters.Select(t => $"{t.Profile.Name} {t.FrequencyHz / 1e6:F3} MHz")),
            SampleRate);

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        var task = Interlocked.Exchange(ref _task, null);
        if (cts is null)
        {
            return;
        }

        await cts.CancelAsync().ConfigureAwait(false);
        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _samples.Writer.TryComplete();
        while (_samples.Reader.TryRead(out var block))
        {
            block.Dispose();
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        // Paced to real time, as a radio would deliver, so decoders see a live stream.
        var clock = Stopwatch.StartNew();
        var startIndex = _sampleIndex;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var block = IqBlock.Rent(BlockSize, _sampleIndex, SampleRate, CenterFrequency);
                try
                {
                    Render(block.WritableSpan);
                    _sampleIndex += BlockSize;

                    var due = TimeSpan.FromSeconds((_sampleIndex - startIndex) / SampleRate) - clock.Elapsed;
                    if (due > TimeSpan.FromMilliseconds(1))
                    {
                        await Task.Delay(due, cancellationToken).ConfigureAwait(false);
                    }

                    await _samples.Writer.WriteAsync(block, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // Not handed over: return the buffer to the pool.
                    block.Dispose();
                    throw;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Simulator failed");
            _samples.Writer.TryComplete(ex);
        }
    }
}

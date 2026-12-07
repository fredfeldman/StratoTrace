using System.Threading.Channels;
using StratoTrace.Core;

namespace StratoTrace.Sdr;

/// <summary>
/// The single seam every SDR backend plugs into. Implementations are not thread-safe for
/// concurrent configuration, but <see cref="Samples"/> may be read from any thread.
/// </summary>
public interface IRadioDevice : IAsyncDisposable
{
    RadioDeviceInfo Info { get; }

    RadioDeviceCapabilities Capabilities { get; }

    bool IsStreaming { get; }

    double CenterFrequency { get; }

    double SampleRate { get; }

    /// <summary>Blocks of IQ samples. Each block must be disposed by the consumer.</summary>
    ChannelReader<IqBlock> Samples { get; }

    void SetCenterFrequency(double hertz);

    void SetSampleRate(double samplesPerSecond);

    void SetAntenna(string antenna);

    /// <summary>Sets the overall gain, in dB. Ignored while automatic gain is enabled.</summary>
    void SetGain(double decibels);

    void SetGain(string element, double decibels);

    void SetAutomaticGain(bool enabled);

    /// <summary>Frequency correction in parts per million.</summary>
    void SetFrequencyCorrection(double partsPerMillion);

    /// <summary>
    /// Vendor escape hatch. Passes a driver-specific key/value straight through to the backend,
    /// covering controls SoapySDR has no first-class API for (bias-T, RF notch, IF mode, ...).
    /// See <see cref="DriverSettings"/> for known keys.
    /// </summary>
    void WriteDriverSetting(string key, string value);

    string? ReadDriverSetting(string key);

    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync();
}

/// <summary>Enumerates and opens devices for one backend.</summary>
public interface IRadioDeviceFactory
{
    string Name { get; }

    bool IsAvailable { get; }

    /// <summary>Why the backend is not available, in words a user can act on; null when it is.</summary>
    string? UnavailableReason => null;

    IReadOnlyList<RadioDeviceInfo> Enumerate();

    IRadioDevice Open(RadioDeviceInfo info);
}

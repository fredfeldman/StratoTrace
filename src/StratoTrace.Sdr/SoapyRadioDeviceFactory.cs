using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Sdr.Interop;

namespace StratoTrace.Sdr;

public sealed class SoapyRadioDeviceFactory : IRadioDeviceFactory
{
    private static readonly string[] PreferredDrivers =
        ["bladerf", "sdrplay", "hackrf", "airspy", "airspyhf", "rtlsdr"];

    private readonly ILogger<SoapyRadioDeviceFactory> _logger;

    public SoapyRadioDeviceFactory(ILogger<SoapyRadioDeviceFactory>? logger = null) =>
        _logger = logger ?? NullLogger<SoapyRadioDeviceFactory>.Instance;

    public string Name => "SoapySDR";

    public bool IsAvailable => SoapyRuntime.IsAvailable;

    public string? UnavailableReason => IsAvailable ? null : SoapyRuntime.FailureReason;

    public IReadOnlyList<RadioDeviceInfo> Enumerate()
    {
        if (!IsAvailable)
        {
            _logger.LogWarning("SoapySDR unavailable: {Reason}", SoapyRuntime.FailureReason);
            return [];
        }

        var results = SoapyMarshal.ReadKwargsList(
            SoapyNative.Enumerate(IntPtr.Zero, out var count), count);

        var devices = results
            .Select(ToDeviceInfo)

            // SDRplay radios are opened without SoapySDR (see SdrplayRadioDeviceFactory), so they aren't listed twice.
            .Where(device => !(Sdrplay.SdrplayRadioDeviceFactory.HandlesSdrplay && SdrplayService.IsSdrplayDriver(device.Driver)))

            // Likewise bladeRFs, when libbladeRF is installed (see BladeRfRadioDeviceFactory).
            .Where(device => !(BladeRf.BladeRfRadioDeviceFactory.HandlesBladeRf
                && string.Equals(device.Driver, BladeRf.BladeRfRadioDeviceFactory.Driver, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(device => Array.IndexOf(PreferredDrivers, device.Driver) is var index && index >= 0
                ? index
                : PreferredDrivers.Length)
            .ThenBy(device => device.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        _logger.LogInformation(
            "SoapySDR {Version} found {Count} device(s) via {ModulePath}",
            SoapyRuntime.ApiVersion, devices.Length, SoapyRuntime.ModulePath);

        return devices;
    }

    public IRadioDevice Open(RadioDeviceInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        SoapyRuntime.EnsureAvailable();

        var handle = SoapyNative.MakeStrArgs(info.DeviceString);
        if (handle == IntPtr.Zero)
        {
            throw new SoapyException($"Failed to open '{info.Label}': {SoapyMarshal.LastError()}");
        }

        return new SoapyRadioDevice(handle, info, _logger);
    }

    private static RadioDeviceInfo ToDeviceInfo(Dictionary<string, string> args)
    {
        args.TryGetValue("driver", out var driver);
        args.TryGetValue("label", out var label);
        args.TryGetValue("serial", out var serial);

        driver ??= "unknown";

        return new RadioDeviceInfo
        {
            Driver = driver,
            Label = string.IsNullOrWhiteSpace(label)
                ? string.IsNullOrWhiteSpace(serial) ? driver : $"{driver} ({serial})"
                : label,
            Serial = serial,
            DeviceString = SoapyMarshal.ToDeviceString(args),
            Arguments = args,
            Antennas = AntennasOf(driver),
        };
    }

    /// <summary>
    /// The receive ports of radios whose SoapySDR module always lists the same one, so they can be
    /// offered before the radio is opened. Others are only known once it is.
    /// </summary>
    internal static IReadOnlyList<string> AntennasOf(string driver) => driver.ToLowerInvariant() switch
    {
        "rtlsdr" or "airspy" or "airspyhf" => ["RX"],
        "hackrf" => ["TX/RX"],
        _ => [],
    };
}

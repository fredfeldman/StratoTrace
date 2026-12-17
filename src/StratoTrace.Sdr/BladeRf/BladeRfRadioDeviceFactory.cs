using Microsoft.Extensions.Logging;

namespace StratoTrace.Sdr.BladeRf;

/// <summary>
/// bladeRFs through Nuand's libbladeRF, as HackRFTools reaches them, so no SoapySDR module is
/// needed: Nuand's Windows installer is enough.
/// </summary>
public sealed class BladeRfRadioDeviceFactory(ILogger<BladeRfRadioDeviceFactory> logger) : IRadioDeviceFactory
{
    public const string Driver = "bladerf";

    /// <summary>bladeRFs are handled here, so other backends should leave them out.</summary>
    public static bool HandlesBladeRf => BladeRfApi.IsInstalled;

    public string Name => "bladeRF";

    public bool IsAvailable => HandlesBladeRf;

    public string? UnavailableReason => IsAvailable
        ? null
        : "libbladeRF isn't installed; install the bladeRF software for Windows from nuand.com.";

    public IReadOnlyList<RadioDeviceInfo> Enumerate()
    {
        if (!IsAvailable)
        {
            return [];
        }

        try
        {
            var found = BladeRfApi.ListDevices().Select(device => Describe(device.Product, device.Serial)).ToArray();
            logger.LogInformation("libbladeRF found {Count} radio(s)", found.Length);
            return found;
        }
        catch (Exception ex) when (ex is SoapyException or EntryPointNotFoundException)
        {
            logger.LogWarning(ex, "libbladeRF could not list radios");
            return [];
        }
    }

    public IRadioDevice Open(RadioDeviceInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        logger.LogInformation("Opening {Device} through libbladeRF", info.Label);
        return new BladeRfRadioDevice(info, info.Serial ?? string.Empty, logger);
    }

    internal static RadioDeviceInfo Describe(string product, string serial)
    {
        var name = string.IsNullOrWhiteSpace(product) ? "bladeRF" : product.Trim();
        var shortSerial = serial.Length > 8 ? serial[..8] : serial;
        return new RadioDeviceInfo
        {
            Driver = Driver,
            Label = serial.Length > 0 ? $"{name} {shortSerial}" : name,
            Serial = serial.Length > 0 ? serial : null,
            DeviceString = serial.Length > 0 ? $"driver={Driver},serial={serial}" : $"driver={Driver}",
            Arguments = serial.Length > 0
                ? new Dictionary<string, string> { ["driver"] = Driver, ["serial"] = serial }
                : new Dictionary<string, string> { ["driver"] = Driver },

            // The 2.0 micro reports itself as "bladeRF 2.0" and has RX1 and RX2; the x40/x115 has one RX port.
            Antennas = name.Contains("2.0", StringComparison.Ordinal) ? ["RX1", "RX2"] : ["RX"],
        };
    }
}

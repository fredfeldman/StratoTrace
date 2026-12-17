using Microsoft.Extensions.Logging;

namespace StratoTrace.Sdr.Sdrplay;

/// <summary>How SDRplay radios are reached; set from the app's settings.</summary>
public sealed class SdrplayOptions
{
    /// <summary>
    /// Receive through SDRconnect's headless engine rather than the SDRplay API service, when
    /// SDRconnect is installed. On by default, as in HackRFTools: the engine reaches the radio over
    /// USB itself, which is steadier on PCs where the API service loses the radio.
    /// </summary>
    public bool UseSdrconnect { get; set; } = true;

    /// <summary>SDRconnect's headless engine is installed, so it can be chosen.</summary>
    public static bool SdrconnectInstalled => SdrconnectRadioDevice.IsInstalled;

    /// <summary>SDRconnect will be used for the next start.</summary>
    public bool UsesSdrconnect => UseSdrconnect && SdrconnectRadioDevice.IsInstalled;
}

/// <summary>
/// SDRplay radios without SoapySDR, as HackRFTools reaches them: through SDRconnect's engine or the
/// SDRplay API directly. SoapySDR's SDRplay module is skipped, because a radio unplugged while it
/// is open can only be released by ending the whole app there.
/// </summary>
public sealed class SdrplayRadioDeviceFactory(SdrplayOptions options, ILogger<SdrplayRadioDeviceFactory> logger)
    : IRadioDeviceFactory
{
    public const string Driver = "sdrplay";

    /// <summary>SDRplay radios are handled here, so other backends should leave them out.</summary>
    public static bool HandlesSdrplay => SdrplayApi.IsInstalled || SdrconnectRadioDevice.IsInstalled;

    public string Name => "SDRplay";

    public bool IsAvailable => HandlesSdrplay;

    public string? UnavailableReason => IsAvailable ? null : "Neither the SDRplay API nor SDRconnect is installed.";

    public IReadOnlyList<RadioDeviceInfo> Enumerate()
    {
        if (SdrplayApi.IsInstalled)
        {
            try
            {
                var found = SdrplayApi.ListDevices()
                    .Select(device => Describe(SdrplayApi.ModelName(device.HwVer), device.Serial, SdrplayApi.Antennas(device.HwVer)))
                    .ToArray();
                logger.LogInformation("SDRplay API found {Count} radio(s)", found.Length);
                return found;
            }
            catch (SoapyException ex) when (options.UsesSdrconnect)
            {
                // SDRconnect doesn't need the API service, so offer the radio it will find.
                logger.LogWarning("SDRplay API could not list radios ({Reason}); offering SDRconnect's", ex.Message);
            }
        }

        return options.UsesSdrconnect ? [Describe("RSP", string.Empty, [])] : [];
    }

    public IRadioDevice Open(RadioDeviceInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var serial = info.Serial ?? string.Empty;
        if (options.UsesSdrconnect)
        {
            logger.LogInformation("Opening {Device} through SDRconnect's engine", info.Label);
            return new SdrconnectRadioDevice(info, serial, logger);
        }

        logger.LogInformation("Opening {Device} through the SDRplay API", info.Label);
        return new SdrplayApiRadioDevice(info, serial, logger);
    }

    private static RadioDeviceInfo Describe(string model, string serial, string[] antennas) => new()
    {
        Driver = Driver,
        Label = serial.Length > 0 ? $"SDRplay {model} {serial}" : $"SDRplay {model}",
        Serial = serial.Length > 0 ? serial : null,
        DeviceString = serial.Length > 0 ? $"driver={Driver},serial={serial}" : $"driver={Driver}",
        Arguments = serial.Length > 0
            ? new Dictionary<string, string> { ["driver"] = Driver, ["serial"] = serial }
            : new Dictionary<string, string> { ["driver"] = Driver },
        Antennas = antennas,
    };
}
